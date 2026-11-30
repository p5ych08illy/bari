using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Bari.Core.Build.Dependencies.Protocol;
using Bari.Core.Generic;
using MD5 = System.Security.Cryptography.MD5;

namespace Bari.Core.Build.Cache
{
    /// <summary>
    /// Build cache storing build outputs together with their actual dependency fingerprint
    /// in the file system.
    /// </summary>
    public class FileBuildCache : IBuildCache, IDisposable
    {
        private readonly log4net.ILog log = log4net.LogManager.GetLogger(typeof(FileBuildCache));

        private const string DepsFileName = ".deps";
        private const string NamesFileName = ".names";
        private const string SnapshotFileName = ".snapshot";
        private const string PendingFileName = ".pending";

        private sealed record SnapshotManifest(string NamesHash, string FingerprintHash, long[] PayloadLengths);
        private sealed record CachedOutput(TargetRelativePath Path, string PayloadFile);
        private sealed record CacheSnapshot(byte[] Fingerprint, IReadOnlyList<CachedOutput> Outputs);

        private readonly Lazy<IFileSystemDirectory> cacheRoot;
        private readonly IProtocolSerializer protocolSerializer;
        private readonly IDictionary<BuildKey, ReaderWriterLockSlim> locks;

        private readonly MD5 md5a = MD5.Create();
        private readonly MD5 md5b = MD5.Create();

        /// <summary>
        /// Constructs the cache
        /// </summary>
        /// <param name="cacheRoot">Root directory where the cache will store its contents.</param>
        /// <param name="protocolSerializer">The serializer to be used for saving dependency fingerprint protocols</param>
        public FileBuildCache([CacheRoot] Lazy<IFileSystemDirectory> cacheRoot, IProtocolSerializer protocolSerializer)
        {
            this.cacheRoot = cacheRoot;
            this.protocolSerializer = protocolSerializer;
            locks = new Dictionary<BuildKey, ReaderWriterLockSlim>();
        }

        /// <summary>
        /// Locks the cache for a given builder. 
        /// 
        /// <para>Until calling <see cref="IBuildCache.UnlockForBuilder"/>, it is guaranteed that no
        /// <see cref="IBuildCache.Store"/> operation will be ran for the given builder from other
        /// threads.</para>
        /// </summary>
        /// <param name="builder">Builder key</param>
        public void LockForBuilder(BuildKey builder)
        {
            var lck = GetOrCreateLock(builder);
            lck.EnterUpgradeableReadLock();
        }

        /// <summary>
        /// Removes the lock put by the <see cref="IBuildCache.LockForBuilder"/> method.
        /// </summary>
        /// <param name="builder">Builder key</param>
        public void UnlockForBuilder(BuildKey builder)
        {
            ReaderWriterLockSlim lck;
            if (locks.TryGetValue(builder, out lck))
                lck.ExitUpgradeableReadLock();
        }

        /// <summary>
        /// Store build outputs in the cache by reading them from the file system
        /// </summary>
        /// <param name="builder">Builder key (first part of the key)</param>
        /// <param name="fingerprint">Dependency fingerprint created when the builder was executed (second part of the key)</param>
        /// <param name="outputs">Target-relative path of the build outputs to be cached</param>
        /// <param name="targetRoot">File system abstraction of the root target directory</param>
        public void Store(BuildKey builder, IDependencyFingerprint fingerprint, IEnumerable<TargetRelativePath> outputs, IFileSystemDirectory targetRoot)
        {
            var lck = GetOrCreateLock(builder);
            lck.EnterWriteLock();
            try
            {
                var cacheDir = cacheRoot.Value.GetChildDirectory(GetCacheDirectoryName(builder), createIfMissing: true);

                // Publish the cache entry only after writing its entire payload and metadata.
                // A process stopped at any earlier point leaves a cache miss.
                using (cacheDir.CreateTextFile(PendingFileName)) { }
                if (cacheDir.Exists(DepsFileName))
                    cacheDir.DeleteFile(DepsFileName);

                var payloadLengths = SaveOutputs(outputs, targetRoot, cacheDir);
                SaveDependencyFingerprint(fingerprint, cacheDir);
                var manifest = new SnapshotManifest(
                    HashText(ReadText(cacheDir, NamesFileName)),
                    Convert.ToHexString(SHA256.HashData(ReadBytes(cacheDir, DepsFileName))),
                    payloadLengths);
                using (var file = cacheDir.CreateTextFile(SnapshotFileName))
                    file.Write(JsonSerializer.Serialize(manifest));
                cacheDir.DeleteFile(PendingFileName);
            }
            finally
            {
                lck.ExitWriteLock();
            }
        }

        /// <summary>
        /// Checks if the cache contains stored outputs for a given builder with a given dependency fingerprint
        /// 
        /// <para>If <see cref="IBuildCache.Restore"/> will be also called, the cache must be locked first using
        /// the <see cref="IBuildCache.LockForBuilder"/> method.</para>
        /// </summary>
        /// <param name="builder">Builder key</param>
        /// <param name="fingerprint">Current dependency fingerprint</param>
        /// <returns>Returns <c>true</c> if there are stored outputs for the given builder and fingerprint combination.</returns>
        public bool Contains(BuildKey builder, IDependencyFingerprint fingerprint)
        {
            var lck = GetOrCreateLock(builder);
            lck.EnterReadLock();
            try
            {
                var snapshot = ReadSnapshot(builder, GetCacheDirectory(builder));
                if (snapshot == null)
                    return false;

                using var current = new MemoryStream();
                fingerprint.Save(protocolSerializer, current);
                return current.ToArray().SequenceEqual(snapshot.Fingerprint);
            }
            finally
            {
                lck.ExitReadLock();
            }
        }

        /// <summary>
        /// Checks if the cache contains stored outputs for a given builder with any dependency fingerprint
        /// </summary>
        /// <param name="builder">Builder key</param>
        /// <returns>Returns <c>true</c> if there are stored outputs for the given builder.</returns>
        public bool ContainsAny(BuildKey builder)
        {
            var lck = GetOrCreateLock(builder);
            lck.EnterReadLock();
            try
            {
                return ReadSnapshot(builder, GetCacheDirectory(builder)) != null;
            }
            finally
            {
                lck.ExitReadLock();
            }
        }

        /// <summary>
        /// Restores the stored files for a given builder to a file system directory
        /// 
        /// <para>The cache only stores the latest stored results and this is what will be restored
        /// to the target directory. To verify if it was generated with the correct dependency fingerprint,
        /// use <see cref="IBuildCache.Contains"/>.</para>
        /// <para>To ensure thread safety, use <see cref="IBuildCache.LockForBuilder"/>.</para>
        /// </summary>
        /// <param name="builder">Builder key</param>
        /// <param name="targetRoot">Target file system directory</param>
        /// <param name="aggressive">If <c>true</c>, files in the target directory won't be checked by hash before overriding them</param>
        /// <param name="aggressiveExceptions">Exceptions to the aggresivve mode. Can be <c>null</c> if not used.</param>
        /// <returns>Returns the target root relative paths of all the restored files</returns>
        public
        ISet<TargetRelativePath> Restore(BuildKey builder, IFileSystemDirectory targetRoot, bool aggressive, Regex[] aggressiveExceptions = null)
        {
            var lck = GetOrCreateLock(builder);
            lck.EnterReadLock();
            try
            {
                var cacheDir = GetCacheDirectory(builder);
                var snapshot = ReadSnapshot(builder, cacheDir);
                if (snapshot == null)
                    throw new InvalidDataException("Incomplete build cache snapshot: " + builder);

                var result = new HashSet<TargetRelativePath>();
                foreach (var output in snapshot.Outputs)
                {
                    if (output.PayloadFile != null)
                    {
                        var fullPath = (string)output.Path;
                        if (aggressive && BeAggressive(aggressiveExceptions, fullPath))
                            cacheDir.CopyFile(output.PayloadFile, targetRoot, fullPath);
                        else
                        {
                            if (aggressive)
                                log.DebugFormat("Agressive cache restore is disabled for file {0}", fullPath);

                            CopyIfDifferent(cacheDir, output.PayloadFile, targetRoot, fullPath);
                        }
                    }
                    result.Add(output.Path);
                }
                return result;
            }
            finally
            {
                lck.ExitReadLock();
            }
        }

        private IFileSystemDirectory GetCacheDirectory(BuildKey builder) =>
            cacheRoot.Value.GetChildDirectory(GetCacheDirectoryName(builder));

        private CacheSnapshot ReadSnapshot(BuildKey builder, IFileSystemDirectory cacheDir)
        {
            if (cacheDir == null || cacheDir.Exists(PendingFileName) ||
                !cacheDir.Exists(DepsFileName) || !cacheDir.Exists(NamesFileName))
                return null;

            var hasManifest = cacheDir.Exists(SnapshotFileName);
            // Only verified snapshots may drive output deletion. Other builders may
            // continue to reuse legacy snapshots such as downloaded dependencies.
            if (!hasManifest && typeof(ITracksBuildOutputs).IsAssignableFrom(builder.Type))
                return null;

            try
            {
                cacheDir.InvalidateCacheFileData();
                var fingerprint = ReadBytes(cacheDir, DepsFileName);
                var names = ReadText(cacheDir, NamesFileName);
                var manifest = hasManifest ? JsonSerializer.Deserialize<SnapshotManifest>(ReadText(cacheDir, SnapshotFileName)) : null;
                if (hasManifest && (manifest?.PayloadLengths == null ||
                    manifest.NamesHash != HashText(names) ||
                    manifest.FingerprintHash != Convert.ToHexString(SHA256.HashData(fingerprint))))
                    return null;

                using var reader = new StringReader(names);
                var outputs = new List<CachedOutput>();
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    var parts = line.Split(';');
                    var index = outputs.Count;
                    if (parts.Length != 2 || (manifest != null && index >= manifest.PayloadLengths.Length))
                        return null;

                    var fileName = index.ToString(CultureInfo.InvariantCulture);
                    var exists = cacheDir.Exists(fileName);
                    var length = manifest == null ? (exists ? cacheDir.GetFileSize(fileName) : -1) : manifest.PayloadLengths[index];
                    if (length < -1 || (length >= 0 && (!exists || cacheDir.GetFileSize(fileName) != length)))
                        return null;

                    outputs.Add(new CachedOutput(new TargetRelativePath(parts[0], parts[1]), length < 0 ? null : fileName));
                }

                if ((manifest != null && outputs.Count != manifest.PayloadLengths.Length) || cacheDir.Exists(PendingFileName))
                    return null;

                return new CacheSnapshot(fingerprint, outputs);
            }
            catch (Exception error) when (error is IOException or JsonException or ArgumentException)
            {
                log.WarnFormat("Could not read build cache {0}: {1}", builder, error.Message);
                return null;
            }
        }

        private static string HashText(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

        private static byte[] ReadBytes(IFileSystemDirectory directory, string name)
        {
            using var file = directory.ReadBinaryFile(name);
            using var content = new MemoryStream();
            file.CopyTo(content);
            return content.ToArray();
        }

        private static string ReadText(IFileSystemDirectory directory, string name)
        {
            using var file = directory.ReadTextFile(name);
            return file.ReadToEnd();
        }

        private static bool BeAggressive(IEnumerable<Regex> aggressiveExceptions, string fullPath)
        {
            return aggressiveExceptions == null ||
                   !aggressiveExceptions.Any(r => r.IsMatch(fullPath));
        }

        /// <summary>
        /// Copies a source file to a target location, but only if it does not exist yet, with the same MD5 checksum
        /// as the source
        /// </summary>
        /// <param name="sourceDirectory">Source root directory</param>
        /// <param name="sourceFileName">Source file's relative path</param>
        /// <param name="targetRoot">Target root directory</param>
        /// <param name="targetRelativePath">Target file's relative path</param>
        private void CopyIfDifferent(IFileSystemDirectory sourceDirectory, string sourceFileName, IFileSystemDirectory targetRoot, string targetRelativePath)
        {
            bool copy = true;
            long sourceSize = sourceDirectory.GetFileSize(sourceFileName);
            if (targetRoot.Exists(targetRelativePath))
            {
                long targetSize = targetRoot.GetFileSize(targetRelativePath);
                if (sourceSize == targetSize)
                {
                    var sourceChecksum = Task.Factory.StartNew(() => ComputeChecksum(md5a, sourceDirectory, sourceFileName));
                    var targetChecksum = Task.Factory.StartNew(() => ComputeChecksum(md5b, targetRoot, targetRelativePath));

                    copy = !sourceChecksum.Result.SequenceEqual(targetChecksum.Result);
                }
            }

            if (copy)
            {
                sourceDirectory.CopyFile(sourceFileName, targetRoot, targetRelativePath);
            }
            else
            {
                log.DebugFormat("File {0} is the same as the cached one", targetRelativePath);
            }
        }

        private byte[] ComputeChecksum(HashAlgorithm hash, IFileSystemDirectory root, string path)
        {
            using (var stream = root.ReadBinaryFile(path))
            using (var bufferedStream = new BufferedStream(stream, 1048576))            
            {
                return hash.ComputeHash(bufferedStream);
            }
        }

        /// <summary>
        /// Gets an existing lock or creates a new one
        /// </summary>
        /// <param name="builder">Builder key used as a key to get locks</param>
        /// <returns>Returns a reader-writer lock</returns>
        private ReaderWriterLockSlim GetOrCreateLock(BuildKey builder)
        {
            ReaderWriterLockSlim lck;
            if (!locks.TryGetValue(builder, out lck))
                locks.Add(builder, lck = new ReaderWriterLockSlim());
            return lck;
        }

        /// <summary>
        /// Copies output files to the cache directory, and also saves a '.names' file referring to he original target relative
        /// paths of these files.
        /// </summary>
        /// <param name="outputs">Build outputs to be copied</param>
        /// <param name="targetRoot">Root directory for the build outputs</param>
        /// <param name="cacheDir">Target directory for the copy operation</param>
        private long[] SaveOutputs(IEnumerable<TargetRelativePath> outputs, IFileSystemDirectory targetRoot, IFileSystemDirectory cacheDir)
        {
            var payloadLengths = new List<long>();
            using var names = cacheDir.CreateTextFile(NamesFileName);
            foreach (var outputPath in outputs)
            {
                try
                {
                    var fileName = payloadLengths.Count.ToString(CultureInfo.InvariantCulture);
                    var length = -1L;
                    if (targetRoot.Exists(outputPath))
                    {
                        targetRoot.CopyFile(outputPath, cacheDir, fileName);
                        length = targetRoot.GetFileSize(outputPath);
                        if (cacheDir.GetFileSize(fileName) != length)
                            throw new IOException("Incomplete cached output: " + outputPath);
                    }
                    else if (cacheDir.Exists(fileName))
                    {
                        // No physical payload is expected for a virtual output.
                        cacheDir.DeleteFile(fileName);
                        cacheDir.InvalidateCacheFileData(fileName);
                    }

                    names.WriteLine("{0};{1}", outputPath.RelativeRoot, outputPath.RelativePath);
                    payloadLengths.Add(length);
                }
                catch (IOException ex)
                {
                    log.WarnFormat("IOException while reading {0}: {1}", outputPath, ex.Message);
                    if (!outputPath.RelativePath.EndsWith(".vshost.exe", StringComparison.OrdinalIgnoreCase))
                        throw;
                }
            }

            return payloadLengths.ToArray();
        }

        /// <summary>
        /// Saves a dependency fingerprint to the cache directory
        /// </summary>
        /// <param name="fingerprint">Fingerprint to be saved</param>
        /// <param name="cacheDir">Target directory</param>
        private void SaveDependencyFingerprint(IDependencyFingerprint fingerprint, IFileSystemDirectory cacheDir)
        {
            using (var depStream = cacheDir.CreateBinaryFile(DepsFileName))
                fingerprint.Save(protocolSerializer, depStream);
        }

        /// <summary>
        /// Gets the directory name associated with a given Builder key
        /// </summary>
        /// <param name="builder">Builder key</param>
        /// <returns>Returns a valid directory name</returns>
        private static string GetCacheDirectoryName(BuildKey builder)
        {
            return builder.ToString().Replace("/", "___");
        }

        public void Dispose()
        {
            md5a.Dispose();
            md5b.Dispose();
        }
    }
}

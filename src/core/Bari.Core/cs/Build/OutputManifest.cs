using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Bari.Core.Generic;

namespace Bari.Core.Build
{
    /// <summary>Tracks generated files independently of the goal-specific build cache.</summary>
    public sealed class OutputManifest
    {
        private const int CurrentVersion = 2;
        private readonly string path;
        private readonly IFileSystemDirectory output;

        public OutputManifest(IFileSystemDirectory targetRoot, IFileSystemDirectory output, string producer)
        {
            this.output = output;
            var root = (LocalFileSystemDirectory)targetRoot;
            var relativeOutput = root.GetRelativePath(output);
            path = Path.Combine(root.AbsolutePath, ".bari-output", producer, relativeOutput, "files.json");
        }

        public static StringComparer PathComparer => OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        public sealed class State
        {
            public int Version { get; set; }
            public string[] Files { get; set; }
        }

        public IEnumerable<string> Read()
        {
            if (!File.Exists(path))
                return Array.Empty<string>();

            try
            {
                var state = JsonSerializer.Deserialize<State>(File.ReadAllText(path));
                // Version 1 recorded planned or unverified paths. Never use them for deletion.
                return state?.Version == CurrentVersion && state.Files != null ? state.Files : Array.Empty<string>();
            }
            catch (JsonException)
            {
                return Array.Empty<string>();
            }
        }

        public void Write(IEnumerable<string> files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var state = new State { Version = CurrentVersion, Files = files.Distinct(PathComparer).ToArray() };
                File.WriteAllText(temporary, JsonSerializer.Serialize(state));
                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
        }

        public void DeleteExcept(IEnumerable<string> previous, IEnumerable<string> keep)
        {
            var localOutput = (LocalFileSystemDirectory)output;
            var outputRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(localOutput.AbsolutePath));
            if (File.GetAttributes(outputRoot).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Cannot clean a linked output directory: " + outputRoot);

            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var prefix = Path.EndsInDirectorySeparator(outputRoot) ? outputRoot : outputRoot + Path.DirectorySeparatorChar;
            foreach (var relativePath in previous.Except(keep, PathComparer))
            {
                // Manifests contain paths relative to a generated output directory.
                if (string.IsNullOrEmpty(relativePath) || Path.IsPathRooted(relativePath) ||
                    relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(part => part is "." or ".."))
                    throw new IOException("Invalid output path in " + path + ": " + relativePath);

                var fullPath = Path.GetFullPath(relativePath, outputRoot);
                if (!fullPath.StartsWith(prefix, comparison) ||
                    PathComparer.Equals(fullPath, outputRoot))
                    throw new IOException("Output path escapes its directory: " + relativePath);

                var parent = Path.GetDirectoryName(fullPath);
                while (!PathComparer.Equals(parent, outputRoot))
                {
                    if (Directory.Exists(parent) && File.GetAttributes(parent).HasFlag(FileAttributes.ReparsePoint))
                        throw new IOException("Cannot clean output through a directory link: " + parent);
                    parent = Path.GetDirectoryName(parent);
                }

                output.DeleteFile(relativePath);
                output.InvalidateCacheFileData(relativePath);
            }
        }
    }
}

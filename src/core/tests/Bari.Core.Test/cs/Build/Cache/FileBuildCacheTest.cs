using System;
using System.IO;
using Bari.Core.Build;
using Bari.Core.Build.Cache;
using Bari.Core.Build.Dependencies.Protocol;
using Bari.Core.Generic;
using Bari.Core.Test.Helper;
using Moq;
using NUnit.Framework;

namespace Bari.Core.Test.Build.Cache
{
    [TestFixture]
    public class FileBuildCacheTest
    {
        private static readonly BuildKey TestKey = new BuildKey(typeof(ITracksBuildOutputs), "test");

        [TestCase(".names")]
        [TestCase(".pending")]
        [TestCase("0")]
        public void IncompleteSnapshotCannotRestoreOrReplaceTheCurrentOutput(string damagedFile)
        {
            using var cacheDirectory = new TempDirectory();
            using var targetDirectory = new TempDirectory();
            using var cache = CreateCache(cacheDirectory);
            var target = new LocalFileSystemDirectory(targetDirectory);
            var fingerprint = CreateFingerprint();
            var output = new TargetRelativePath("", "module.dll");
            var currentFile = Path.Combine(targetDirectory, "module.dll");

            File.WriteAllText(currentFile, "cached output");
            cache.Store(TestKey, fingerprint, new[] { output }, target);
            Assert.That(cache.Contains(TestKey, fingerprint), Is.True);

            // Models a truncated names table, interrupted publication, or missing payload content.
            File.WriteAllText(Path.Combine(cacheDirectory, TestKey.ToString(), damagedFile), "");
            File.WriteAllText(currentFile, "last usable output");

            Assert.That(cache.Contains(TestKey, fingerprint), Is.False);
            Assert.That(cache.ContainsAny(TestKey), Is.False);
            Assert.Throws<InvalidDataException>(() => cache.Restore(TestKey, target, true));
            Assert.That(File.ReadAllText(currentFile), Is.EqualTo("last usable output"));
        }

        [Test]
        public void AnIntentionallyVirtualResultDoesNotRestoreAnOlderPhysicalPayload()
        {
            using var cacheDirectory = new TempDirectory();
            using var targetDirectory = new TempDirectory();
            using var cache = CreateCache(cacheDirectory);
            var target = new LocalFileSystemDirectory(targetDirectory);
            var fingerprint = CreateFingerprint();
            var output = new TargetRelativePath("", "virtual-or-physical.txt");
            var file = Path.Combine(targetDirectory, output.RelativePath);

            File.WriteAllText(file, "output");
            cache.Store(TestKey, fingerprint, new[] { output }, target);
            File.Delete(file);
            cache.Store(TestKey, fingerprint, new[] { output }, target);

            Assert.That(cache.Contains(TestKey, fingerprint), Is.True);
            Assert.That(cache.Restore(TestKey, target, true), Is.EqualTo(new[] { output }));
            Assert.That(File.Exists(file), Is.False);
        }

        private static FileBuildCache CreateCache(string directory) =>
            new FileBuildCache(new Lazy<IFileSystemDirectory>(() => new LocalFileSystemDirectory(directory)),
                Mock.Of<IProtocolSerializer>());

        private static IDependencyFingerprint CreateFingerprint()
        {
            var fingerprint = new Mock<IDependencyFingerprint>();
            fingerprint.Setup(value => value.Save(It.IsAny<IProtocolSerializer>(), It.IsAny<Stream>()))
                .Callback<IProtocolSerializer, Stream>((serializer, stream) => stream.WriteByte(0x42));
            return fingerprint.Object;
        }
    }
}

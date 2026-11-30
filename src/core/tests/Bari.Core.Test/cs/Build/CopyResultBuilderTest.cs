using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Bari.Core.Build;
using Bari.Core.Generic;
using Bari.Core.Test.Helper;
using Moq;
using NUnit.Framework;

namespace Bari.Core.Test.Build
{
    [TestFixture]
    public class CopyResultBuilderTest
    {
        [Test]
        public void FailedProductCopyDoesNotClaimAnUntouchedUserFile()
        {
            using var temp = new TempDirectory();
            var target = new LocalFileSystemDirectory(temp);
            target.CreateDirectory("module");
            var product = target.CreateDirectory("product");
            File.WriteAllText(Path.Combine(temp, "module", "baseline.txt"), "debug output");
            File.WriteAllText(Path.Combine(temp, "module", "01-added.txt"), "release output");
            File.WriteAllText(Path.Combine(temp, "module", "03-keep.txt"), "generated replacement");

            var note = Path.Combine(temp, "product", "03-keep.txt");
            File.WriteAllText(note, "user file");

            var source = Mock.Of<IBuilder>();
            var builder = CreateProductBuilder(source, target, product);
            var context = new Mock<IBuildContext>();
            var baseline = new SortedSet<TargetRelativePath> { new TargetRelativePath("module", "baseline.txt") };
            context.Setup(c => c.GetResults(source)).Returns(baseline);
            builder.Run(context.Object);

            // This ordered result set publishes one file, then fails before reaching the user's file.
            var release = new SortedSet<TargetRelativePath>
            {
                new TargetRelativePath("module", "01-added.txt"),
                new TargetRelativePath("module", "02-missing.txt"),
                new TargetRelativePath("module", "03-keep.txt")
            };
            context.Setup(c => c.GetResults(source)).Returns(release);
            Assert.That(() => builder.Run(context.Object), Throws.InstanceOf<IOException>());
            Assert.That(File.ReadAllText(note), Is.EqualTo("user file"));

            context.Setup(c => c.GetResults(source)).Returns(baseline);
            builder.Run(context.Object);

            Assert.That(File.ReadAllText(note), Is.EqualTo("user file"));
            Assert.That(File.Exists(Path.Combine(temp, "product", "01-added.txt")), Is.False);
        }

        [Test]
        public void ProductCopySkippedForAnEqualFileStampDoesNotClaimTheDestination()
        {
            using var temp = new TempDirectory();
            var target = new LocalFileSystemDirectory(temp);
            target.CreateDirectory("module");
            var product = target.CreateDirectory("product");
            var original = Path.Combine(temp, "module", "keep.txt");
            var note = Path.Combine(temp, "product", "keep.txt");
            File.WriteAllText(original, "output");
            File.WriteAllText(note, "manual");
            File.SetLastWriteTimeUtc(note, File.GetLastWriteTimeUtc(original));

            var source = Mock.Of<IBuilder>();
            var builder = CreateProductBuilder(source, target, product);
            var context = new Mock<IBuildContext>();
            var release = new HashSet<TargetRelativePath> { new TargetRelativePath("module", "keep.txt") };
            context.Setup(c => c.GetResults(source)).Returns(release);
            builder.Run(context.Object);
            Assert.That(File.ReadAllText(note), Is.EqualTo("manual"));

            context.Setup(c => c.GetResults(source)).Returns(new HashSet<TargetRelativePath>());
            builder.Run(context.Object);

            Assert.That(File.ReadAllText(note), Is.EqualTo("manual"));
        }

        private static CopyResultBuilder CreateProductBuilder(IBuilder source, IFileSystemDirectory target, IFileSystemDirectory product)
        {
            var builder = new CopyResultBuilder(source, target, product);
            typeof(CopyResultBuilder).GetProperty("SynchronizeProductOutput", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(builder, true);
            return builder;
        }
    }
}

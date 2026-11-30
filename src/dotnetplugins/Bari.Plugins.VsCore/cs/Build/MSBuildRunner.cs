using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Bari.Core.Build;
using Bari.Core.Build.Cache;
using Bari.Core.Build.Dependencies;
using Bari.Core.Generic;
using Bari.Core.Model;
using Bari.Plugins.VsCore.Model;
using Bari.Plugins.VsCore.Tools;
using Bari.Plugins.VsCore.Tools.Versions;

namespace Bari.Plugins.VsCore.Build
{
    /// <summary>
    /// Builder for running MSBuild on a Visual Studio solution file.
    /// </summary>
    [AggressiveCacheRestore(Exceptions = new[] { @".+\.vshost\.exe$" })]
    public class MSBuildRunner : BuilderBase<MSBuildRunner>, IEquatable<MSBuildRunner>, ITracksBuildOutputs
    {
        private readonly SlnBuilder slnBuilder;
        private readonly TargetRelativePath slnPath;
        private readonly bool restore;
        private readonly bool includeOutputSubdirectories;
        private readonly IFileSystemDirectory targetRoot;
        private readonly IMSBuild msbuild;
        private Dictionary<string, HashSet<string>> previousRuntimeFiles;

        /// <summary>
        /// Constructs the builder
        /// </summary>
        /// <param name="slnBuilder">Sub task building the solution file, used as a dependency</param>
        /// <param name="slnPath">Path of the generated solution file</param>
        /// <param name="version">MSBuild version to use</param>
        /// <param name="restore">Is nuget resotre needed?</param>
        /// <param name="includeOutputSubdirectories">Whether nested module outputs are exposed as build results</param>
        /// <param name="targetRoot">Target directory</param>
        /// <param name="msbuildFactory">Factory to get the MSBuild implementation to use</param>
        public MSBuildRunner(SlnBuilder slnBuilder, TargetRelativePath slnPath, MSBuildVersion version, bool restore, bool includeOutputSubdirectories,
                             [TargetRoot] IFileSystemDirectory targetRoot, IMSBuildFactory msbuildFactory)
        {
            this.slnBuilder = slnBuilder;
            this.slnPath = slnPath;
            this.restore = restore;
            this.includeOutputSubdirectories = includeOutputSubdirectories;
            this.targetRoot = targetRoot;
            msbuild = msbuildFactory.CreateMSBuild(version);
        }

        /// <summary>
        /// Dependencies required for running this builder
        /// </summary>
        public override IDependencies Dependencies
        {
            get
            {
                return MultipleDependenciesHelper.CreateMultipleDependencies(
                    new HashSet<IDependencies>(new IDependencies[]
                    {
                        new SubtaskDependency(slnBuilder),
                        slnBuilder.FullSourceDependencies,

                        // The NuGet restore outputs live outside the build cache's reach, in
                        // target/tmp/[module]/[project]/obj, so a cache hit could otherwise report
                        // success over a target directory where project.assets.json is missing.
                        new NuGetRestoreStateDependencies(targetRoot, slnBuilder.Projects)
                    }));
            }
        }

        /// <summary>
        /// Gets an unique identifier which can be used to identify cached results
        /// </summary>
        public override string Uid
        {
            get { return slnBuilder.Uid + "__output-manifest-v2" + (includeOutputSubdirectories ? "__with-subdirs" : "__root-files"); }
        }

        public override IEnumerable<IBuilder> Prerequisites
        {
            get { return new[] { slnBuilder }; }
        }

        public override void AddPrerequisite(IBuilder target)
        {
            if (!ReferenceEquals(target, slnBuilder))
                throw new Exception(String.Format("Unexpected override of msbuild runner's source from {0} to {1}", slnBuilder, target));
        }

        public override void RemovePrerequisite(IBuilder target)
        {
            if (ReferenceEquals(target, slnBuilder))
                throw new Exception(String.Format("Unexpected removal of msbuild runner's source: {0}", slnBuilder));
        }

        public void CaptureOutputOwnership()
        {
            previousRuntimeFiles = new Dictionary<string, HashSet<string>>(OutputManifest.PathComparer);
            foreach (var projects in ProjectsByOutputDirectory())
            {
                var directory = targetRoot.GetChildDirectory(projects.Key, createIfMissing: true);
                var previous = RuntimeDeploymentFiles.Read(directory, DependencyManifests(projects), runtimePacksOnly: true);
                var manifest = new OutputManifest(targetRoot, directory, "msbuild");
                previous.UnionWith(manifest.Read());
                previousRuntimeFiles.Add(projects.Key, previous);

                // Persist the provenance before MSBuild/cache restore replaces the .deps.json
                // files. If either fails, a subsequent build still knows the old runtime assets.
                if (previous.Count > 0)
                    manifest.Write(previous);
            }
        }

        /// <summary>Runs MSBuild and publishes the outputs of the selected projects.</summary>
        public override ISet<TargetRelativePath> Run(IBuildContext context)
        {
            if (previousRuntimeFiles == null)
                CaptureOutputOwnership();

            msbuild.Run(targetRoot, slnPath, restore);
            targetRoot.InvalidateCacheFileData();

            var outputs = new HashSet<TargetRelativePath>();
            foreach (var projects in ProjectsByOutputDirectory())
            {
                var directory = targetRoot.GetChildDirectory(projects.Key);
                if (directory == null)
                    continue;

                // Preserve discovery of existing MSBuild outputs when compile/copy targets are
                // up to date, including dependency artifacts and files produced by custom targets.
                var retired = new HashSet<string>(previousRuntimeFiles[projects.Key], OutputManifest.PathComparer);
                if (retired.Count > 0)
                {
                    var activeAssets = RuntimeDeploymentFiles.Read(directory, DependencyManifests(directory), runtimePacksOnly: false);
                    retired.ExceptWith(activeAssets);
                    retired.ExceptWith(PrimaryProjectFiles(projects));
                }

                foreach (var file in EnumerateOutputFiles(directory))
                {
                    if (!retired.Contains(file))
                        outputs.Add(new TargetRelativePath(projects.Key, file));
                }

                outputs.ExceptWith(context.GetAllResultsIn(new TargetRelativePath(projects.Key, String.Empty)));
            }

            return outputs;
        }

        public void ReconcileOutputs(IBuildContext context, ISet<TargetRelativePath> outputs)
        {
            var filesByDirectory = outputs.ToLookup(file => file.RelativeRoot, file => file.RelativePath, OutputManifest.PathComparer);
            foreach (var projects in ProjectsByOutputDirectory())
            {
                var directory = targetRoot.GetChildDirectory(projects.Key, createIfMissing: true);
                var manifest = new OutputManifest(targetRoot, directory, "msbuild");
                var previous = previousRuntimeFiles[projects.Key];
                directory.InvalidateCacheFileData();
                var dependencyManifests = DependencyManifests(directory);
                var activeRuntime = RuntimeDeploymentFiles.Read(directory, dependencyManifests, runtimePacksOnly: true);
                if (previous.Count > 0)
                {
                    // Preserve shared assets still declared by other executables in this module.
                    var activeAssets = RuntimeDeploymentFiles.Read(directory, dependencyManifests, runtimePacksOnly: false);
                    var prerequisiteFiles = context.GetAllResultsIn(new TargetRelativePath(projects.Key, String.Empty))
                        .Select(file => Path.GetRelativePath(projects.Key, file));
                    manifest.DeleteExcept(previous, activeAssets.Concat(filesByDirectory[projects.Key])
                        .Concat(prerequisiteFiles).Concat(PrimaryProjectFiles(projects)));
                }

                if (previous.Count > 0 || activeRuntime.Count > 0)
                    manifest.Write(activeRuntime);
            }
        }

        private IEnumerable<IGrouping<string, Project>> ProjectsByOutputDirectory() =>
            slnBuilder.Projects.GroupBy(project => project.RelativeTargetPath, OutputManifest.PathComparer);

        private static string[] DependencyManifests(IEnumerable<Project> projects) =>
            projects.Select(project => project.Name + ".deps.json").ToArray();

        private static string[] DependencyManifests(IFileSystemDirectory directory) =>
            directory.Files.Where(file => file.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase)).ToArray();

        private static IEnumerable<string> PrimaryProjectFiles(IEnumerable<Project> projects) =>
            projects.SelectMany(project => new[] { project.Name + ".dll", project.Name + ".exe" });

        private IEnumerable<string> EnumerateOutputFiles(IFileSystemDirectory directory, string relativePath = "")
        {
            directory.InvalidateCacheFileData();
            foreach (var file in directory.Files)
                yield return Path.Combine(relativePath, file);

            if (includeOutputSubdirectories)
            {
                foreach (var child in directory.ChildDirectories)
                {
                    foreach (var file in EnumerateOutputFiles(directory.GetChildDirectory(child), Path.Combine(relativePath, child)))
                        yield return file;
                }
            }
        }

        public override bool CanRun()
        {
            return true;
        }

        public override Type BuilderType
        {
            get
            {
                return typeof(MSBuildRunner);
            }
        }

        /// <summary>
        /// Returns a string that represents the current object.
        /// </summary>
        /// <returns>
        /// A string that represents the current object.
        /// </returns>
        /// <filterpriority>2</filterpriority>
        public override string ToString()
        {
            return String.Format("[msbuild:{0}]", slnPath);
        }

        /// <summary>
        /// Indicates whether the current object is equal to another object of the same type.
        /// </summary>
        /// <returns>
        /// true if the current object is equal to the <paramref name="other"/> parameter; otherwise, false.
        /// </returns>
        /// <param name="other">An object to compare with this object.</param>
        public bool Equals(MSBuildRunner other)
        {
            if (ReferenceEquals(null, other)) return false;
            if (ReferenceEquals(this, other)) return true;
            return slnBuilder.Equals(other.slnBuilder);
        }

        /// <summary>
        /// Determines whether the specified <see cref="T:System.Object"/> is equal to the current <see cref="T:System.Object"/>.
        /// </summary>
        /// <returns>
        /// true if the specified <see cref="T:System.Object"/> is equal to the current <see cref="T:System.Object"/>; otherwise, false.
        /// </returns>
        /// <param name="obj">The object to compare with the current object. </param><filterpriority>2</filterpriority>
        public override bool Equals(object obj)
        {
            if (ReferenceEquals(null, obj)) return false;
            if (ReferenceEquals(this, obj)) return true;
            if (obj.GetType() != GetType()) return false;
            return Equals((MSBuildRunner)obj);
        }

        /// <summary>
        /// Serves as a hash function for a particular type. 
        /// </summary>
        /// <returns>
        /// A hash code for the current <see cref="T:System.Object"/>.
        /// </returns>
        /// <filterpriority>2</filterpriority>
        public override int GetHashCode()
        {
            return slnBuilder.GetHashCode();
        }

        /// <summary>
        /// Equality operator
        /// </summary>
        public static bool operator ==(MSBuildRunner left, MSBuildRunner right)
        {
            return Equals(left, right);
        }

        /// <summary>
        /// Inequality operator
        /// </summary>
        public static bool operator !=(MSBuildRunner left, MSBuildRunner right)
        {
            return !Equals(left, right);
        }
    }
}

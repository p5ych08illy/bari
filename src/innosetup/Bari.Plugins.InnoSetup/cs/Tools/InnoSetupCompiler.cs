using System;
using System.IO;
using Bari.Core.Generic;
using Bari.Core.Model;
using Bari.Core.Tools;
using Bari.Core.UI;
using Bari.Plugins.InnoSetup.Packager;

namespace Bari.Plugins.InnoSetup.Tools
{
    public class InnoSetupCompiler : DownloadableSelfExtractingExternalTool, IInnoSetupCompiler
    {
        private readonly IFileSystemDirectory suiteRoot;
        private readonly IFileSystemDirectory targetRoot;
        private readonly uint? compilerMajorVersion;
        private string installedCompilerPath;

        public InnoSetupCompiler([SuiteRoot] IFileSystemDirectory suiteRoot, [TargetRoot] IFileSystemDirectory targetRoot, IParameters parameters, Suite suite) :
            base("InnoSetup",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Inno Setup 5"),
                "iscc.exe",
                new Uri("http://www.jrsoftware.org/download.php/ispack-unicode.exe"),
                false, parameters)
        {
            this.suiteRoot = suiteRoot;
            this.targetRoot = targetRoot;
            if (suite.HasParameters("innosetup"))
                compilerMajorVersion = suite.GetParameters<InnoSetupPackagerParameters>("innosetup").CompilerMajorVersion;
        }

        protected override void EnsureToolAvailable()
        {
            if (!compilerMajorVersion.HasValue)
            {
                base.EnsureToolAvailable();
                return;
            }

            var folderName = $"Inno Setup {compilerMajorVersion.Value}";
            foreach (var programFiles in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
            {
                var directory = Environment.GetFolderPath(programFiles);
                if (string.IsNullOrEmpty(directory))
                    continue;

                var compilerPath = Path.Combine(directory, folderName, "ISCC.exe");
                if (File.Exists(compilerPath))
                {
                    installedCompilerPath = compilerPath;
                    return;
                }
            }

            throw new FileNotFoundException($"Inno Setup {compilerMajorVersion.Value} is required by suite.yaml. Install it in its default Program Files directory on this build machine.");
        }

        protected override string ToolPath => installedCompilerPath ?? base.ToolPath;

        protected override string GetInstallerArguments(string targetDir)
        {
            return String.Format("/verysilent /norestart /dir=\"{0}\"", targetDir);
        }

        public void Compile(SuiteRelativePath scriptPath, TargetRelativePath targetPath, string version, Goal targetGoal)
        {
            var platform = targetGoal.Has("x64") ? "x64" : "x86";
            var outputDirectory = Path.GetDirectoryName(Path.Combine(suiteRoot.GetRelativePath(targetRoot), targetPath));

            if (!Run(suiteRoot,
                "/dVERSION=" + version,
                "/dPLATFORM=" + platform,
                "/dGOAL=" + targetGoal.Name,
                $"/o\"{outputDirectory}\"",
                $"\"{(string)scriptPath}\""))
                throw new InvalidOperationException($"Inno Setup failed to compile {scriptPath}. See the compiler output above.");
        }
    }
}
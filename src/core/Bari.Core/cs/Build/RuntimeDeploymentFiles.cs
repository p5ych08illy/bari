using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Bari.Core.Generic;

namespace Bari.Core.Build
{
    /// <summary>Reads deployed .NET assets from an executable's dependency manifest.</summary>
    public static class RuntimeDeploymentFiles
    {
        public static HashSet<string> Read(IFileSystemDirectory directory, IEnumerable<string> manifests, bool runtimePacksOnly)
        {
            var result = new HashSet<string>(OutputManifest.PathComparer);
            foreach (var manifest in manifests)
            {
                if (!directory.Exists(manifest))
                    continue;

                // An incomplete MSBuild run can leave JSON behind. It is never ownership evidence.
                try
                {
                    using var stream = directory.ReadBinaryFile(manifest);
                    using var json = JsonDocument.Parse(stream);
                    var root = json.RootElement;
                    if (!TryGet(root, "runtimeTarget", JsonValueKind.Object, out var target) ||
                        !TryGet(target, "name", JsonValueKind.String, out var targetName) ||
                        !TryGet(root, "targets", JsonValueKind.Object, out var targets) ||
                        !TryGet(targets, targetName.GetString(), JsonValueKind.Object, out var libraries))
                        continue;

                    var deploymentDirectory = Path.GetDirectoryName(manifest) ?? string.Empty;
                    foreach (var library in libraries.EnumerateObject())
                    {
                        if (runtimePacksOnly && !IsRuntimePack(root, library.Name))
                            continue;

                        ReadAssets(library.Value, "runtime", deploymentDirectory, result);
                        ReadAssets(library.Value, "native", deploymentDirectory, result);
                        ReadAssets(library.Value, "resources", deploymentDirectory, result);
                        if (!runtimePacksOnly)
                            ReadAssets(library.Value, "runtimeTargets", deploymentDirectory, result);
                    }
                }
                catch (JsonException)
                {
                    // Keep anything we cannot prove belongs to the old runtime.
                }
            }

            return result;
        }

        private static bool IsRuntimePack(JsonElement root, string name)
        {
            return TryGet(root, "libraries", JsonValueKind.Object, out var libraries) &&
                   TryGet(libraries, name, JsonValueKind.Object, out var entry) &&
                   TryGet(entry, "type", JsonValueKind.String, out var type) &&
                   type.GetString() == "runtimepack";
        }

        private static void ReadAssets(JsonElement library, string section, string deploymentDirectory, HashSet<string> result)
        {
            if (!TryGet(library, section, JsonValueKind.Object, out var assets))
                return;

            foreach (var asset in assets.EnumerateObject())
            {
                var file = Path.GetFileName(asset.Name.Replace('\\', '/'));
                if (string.IsNullOrEmpty(file) || file is "." or ".." or "_._")
                    continue;

                if (section == "resources" && TryGet(asset.Value, "locale", JsonValueKind.String, out var locale))
                {
                    var folder = locale.GetString();
                    if (!string.IsNullOrEmpty(folder) && folder.IndexOfAny(new[] { '/', '\\', ':' }) < 0 && folder is not ("." or ".."))
                        result.Add(Path.Combine(deploymentDirectory, folder, file));
                }
                else
                {
                    result.Add(Path.Combine(deploymentDirectory, file));
                }
            }
        }

        private static bool TryGet(JsonElement element, string property, JsonValueKind kind, out JsonElement value)
        {
            value = default;
            return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out value) && value.ValueKind == kind;
        }
    }
}

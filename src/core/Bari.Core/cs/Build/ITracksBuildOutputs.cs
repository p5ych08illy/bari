using System.Collections.Generic;
using Bari.Core.Generic;

namespace Bari.Core.Build
{
    /// <summary>Tracks physical output ownership across a build or cache restore.</summary>
    public interface ITracksBuildOutputs
    {
        void CaptureOutputOwnership();
        void ReconcileOutputs(IBuildContext context, ISet<TargetRelativePath> outputs);
    }
}

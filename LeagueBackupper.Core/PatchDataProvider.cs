using LeagueBackupper.Core.Structure;

namespace LeagueBackupper.Core;

public abstract class PatchDataProvider : IDisposable
{
    public abstract void Init(PatchInfo patchInfo);
    public abstract Stream ResolvePatchFileStream(PatchFileInfo pf);
    public virtual void Dispose() { }
}
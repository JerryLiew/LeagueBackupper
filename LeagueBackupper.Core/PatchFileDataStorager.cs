using LeagueBackupper.Core.Structure;

namespace LeagueBackupper.Core;

public abstract class PatchFileDataStorager
{
    public abstract void Init(PatchInfo patchInfo);
    // Called after the input's complete content hash is known, before opening its second-pass stream.
    public virtual bool TryReusePatchFile(PatchFileInfo file) => false;
    public abstract void WritePatchFile(PatchFileInfo pf, Stream clientFileStream);
    public virtual void WritePreparedPatchFile(PatchFileInfo file, Stream input, PreparedBackupFile prepared) => WritePatchFile(file, input);
    public abstract void Complete();
}
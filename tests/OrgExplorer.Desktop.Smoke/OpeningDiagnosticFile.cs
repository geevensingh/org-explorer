#nullable enable
using System;
using System.IO;

namespace OrgExplorer.Desktop.Smoke;

public static class OpeningDiagnosticFile
{
    public static void Publish(string path, byte[] bytes, Func<string, FileStream>? create = null)
    {
        path = Path.GetFullPath(path);
        var stage = Path.Combine(Path.GetDirectoryName(path)!, ".stage-" + Guid.NewGuid().ToString("N"));
        using (var stream = create is null
            ? new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None)
            : create(stage))
        {
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush(true);
        }
        File.Move(stage, path, overwrite: false);
    }
}

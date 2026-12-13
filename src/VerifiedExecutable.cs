using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

// A portable app can be moved or replaced while its old instance is in the
// tray. Do not elevate a replacement just because it occupies the original path.
internal sealed class VerifiedExecutable
{
    internal string FileName { get; }
    readonly byte[] digest;

    internal VerifiedExecutable(string path)
    {
        if (!LocalPath.IsLocalRoot(path))
        {
            throw new IOException("The application path must be on a local drive.");
        }
        FileName = Path.GetFullPath(path);
        using (var file = Open())
        using (var sha = new SHA256Cng())
        {
            digest = sha.ComputeHash(file);
        }
    }

    FileStream Open()
    {
        if (!LocalPath.IsLocalRoot(FileName))
        {
            throw new IOException("The application path must be on a local drive.");
        }
        LocalPath.EnsureNoReparseAncestors(FileName);
        var file = new FileStream(FileName, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            // A drive letter can map to a network share. Check the handle we will hash.
            LocalPath.GetLocalFinalPath(file.SafeFileHandle);
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    internal FileStream OpenVerified()
    {
        var file = Open();
        try
        {
            using (var sha = new SHA256Cng())
            {
                if (!digest.SequenceEqual(sha.ComputeHash(file)))
                {
                    throw new IOException("The EXE changed since launch. Exit the tray app and reopen the verified copy.");
                }
            }
            file.Position = 0;
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }
}

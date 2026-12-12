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
        FileName = Path.GetFullPath(path);
        using (var file = Open())
        using (var sha = new SHA256Cng())
        {
            digest = sha.ComputeHash(file);
        }
    }

    FileStream Open()
    {
        if ((File.GetAttributes(FileName) & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException("The application path is redirected.");
        }
        return new FileStream(FileName, FileMode.Open, FileAccess.Read, FileShare.Read);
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

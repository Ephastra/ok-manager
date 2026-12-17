using System.Text;
using ScriptManager.Core.Models;

namespace ScriptManager.Core.Services;

/// <summary>What a downloaded package really is, read from its bytes rather than its name.</summary>
public enum PackageFormat
{
    Unknown,
    Zip,
    SevenZip,
    Rar,
    GZip,
    Msi,
    Nsis,
    InnoSetup,
    /// <summary>A Windows executable that is neither an NSIS nor an Inno Setup installer.</summary>
    Executable
}

/// <summary>
/// Identifies a package by its content so that installs keep working when a project changes how it
/// ships (an ok-script project that moves from a "setup.exe" to a "full.zip", or a MirrorChyan resource
/// whose catalog <see cref="DownloadSource.PackageExtension"/> no longer matches what it serves).
/// </summary>
public static class PackageFormatDetector
{
    // NSIS writes its first header ("…\xEF\xBE\xAD\xDENullsoftInst") right after the PE stub;
    // Inno Setup's loader carries an offset table tagged "rDlPtS" in its resources. Both sit within
    // the first few MiB, so the scan stops well before the payload of a large installer.
    private static readonly byte[] NsisMarker = Encoding.ASCII.GetBytes("NullsoftInst");
    private static readonly byte[] InnoMarker = Encoding.ASCII.GetBytes("rDlPtS");
    private const int ScanLimitBytes = 16 * 1024 * 1024;
    private const int ChunkBytes = 1024 * 1024;

    public static PackageFormat Detect(string path)
    {
        using var stream = File.OpenRead(path);
        Span<byte> head = stackalloc byte[8];
        var read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        if (read < 2)
            return PackageFormat.Unknown;

        if (read >= 4 && head[0] == 'P' && head[1] == 'K' && (head[2] == 3 || head[2] == 5) && (head[3] == 4 || head[3] == 6))
            return PackageFormat.Zip;
        if (read >= 6 && head[..6].SequenceEqual(new byte[] { (byte)'7', (byte)'z', 0xBC, 0xAF, 0x27, 0x1C }))
            return PackageFormat.SevenZip;
        if (read >= 4 && head[..4].SequenceEqual("Rar!"u8))
            return PackageFormat.Rar;
        if (head[0] == 0x1F && head[1] == 0x8B)
            return PackageFormat.GZip;
        if (read >= 8 && head.SequenceEqual(new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 }))
            return PackageFormat.Msi;
        if (head[0] == 'M' && head[1] == 'Z')
            return DetectInstaller(stream);

        return PackageFormat.Unknown;
    }

    private static PackageFormat DetectInstaller(Stream stream)
    {
        stream.Position = 0;
        var overlap = Math.Max(NsisMarker.Length, InnoMarker.Length) - 1;
        var buffer = new byte[ChunkBytes + overlap];
        var carried = 0;
        long scanned = 0;
        while (scanned < ScanLimitBytes)
        {
            var read = stream.Read(buffer, carried, ChunkBytes);
            if (read <= 0)
                break;
            var window = buffer.AsSpan(0, carried + read);
            var nsis = window.IndexOf(NsisMarker);
            var inno = window.IndexOf(InnoMarker);
            if (nsis >= 0 || inno >= 0)
            {
                if (nsis < 0) return PackageFormat.InnoSetup;
                if (inno < 0) return PackageFormat.Nsis;
                return nsis < inno ? PackageFormat.Nsis : PackageFormat.InnoSetup;
            }

            scanned += read;
            carried = Math.Min(overlap, window.Length);
            window[^carried..].CopyTo(buffer);
        }
        return PackageFormat.Executable;
    }

    /// <summary>
    /// The installer type the content asks for, or null when the content does not settle it (a plain
    /// executable may be the program itself, a self-extracting archive or an installer with custom arguments).
    /// </summary>
    public static InstallerType? InstallerTypeFor(PackageFormat format) => format switch
    {
        PackageFormat.Zip or PackageFormat.SevenZip or PackageFormat.Rar or PackageFormat.GZip => InstallerType.Archive,
        PackageFormat.Msi => InstallerType.Msi,
        PackageFormat.Nsis => InstallerType.Nsis,
        PackageFormat.InnoSetup => InstallerType.InnoSetup,
        _ => null
    };

    /// <summary>The file extension a package of this format should carry, or null to keep the current one.</summary>
    public static string? ExtensionFor(PackageFormat format) => format switch
    {
        PackageFormat.Zip => ".zip",
        PackageFormat.SevenZip => ".7z",
        PackageFormat.Rar => ".rar",
        PackageFormat.Msi => ".msi",
        PackageFormat.Nsis or PackageFormat.InnoSetup or PackageFormat.Executable => ".exe",
        _ => null
    };
}

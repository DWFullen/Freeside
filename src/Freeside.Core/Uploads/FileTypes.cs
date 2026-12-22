using System.Text;
using Freeside.Core.Catalog;

namespace Freeside.Core.Uploads;

/// <summary>
/// Installer and archive types, recognised by their content, never by the file name (#105;
/// project.md §5). <see cref="Detect"/> needs the first <see cref="HeadBytes"/> and the last
/// <see cref="TailBytes"/> of the file (a DMG's signature is in its trailer).
/// </summary>
public static class FileTypes
{
    public const int HeadBytes = 4096;
    public const int TailBytes = 512;

    public const string Zip = "zip";
    public const string SevenZip = "7z";
    public const string Gzip = "gzip";
    public const string Xz = "xz";
    public const string Zstd = "zstd";
    public const string Bzip2 = "bzip2";
    public const string Tar = "tar";
    public const string WindowsExecutable = "pe";
    public const string WindowsInstaller = "msi";
    public const string DiskImage = "dmg";
    public const string MacPackage = "pkg";
    public const string AppImage = "appimage";
    public const string Elf = "elf";
    public const string Deb = "deb";
    public const string Rpm = "rpm";
    public const string ShellInstaller = "shell";

    private static readonly string[] _archives = [Zip, SevenZip, Gzip, Xz, Zstd, Bzip2, Tar];

    /// <summary>What each OS accepts: its own installer formats plus common archives.</summary>
    public static IReadOnlyDictionary<BuildOs, IReadOnlySet<string>> Allowed { get; } = new Dictionary<BuildOs, IReadOnlySet<string>>
    {
        [BuildOs.Windows] = new HashSet<string>([WindowsExecutable, WindowsInstaller, .. _archives], StringComparer.Ordinal),
        [BuildOs.MacOS] = new HashSet<string>([DiskImage, MacPackage, .. _archives], StringComparer.Ordinal),
        [BuildOs.Linux] = new HashSet<string>([AppImage, Elf, Deb, Rpm, ShellInstaller, .. _archives], StringComparer.Ordinal),
    };

    /// <summary>The type the bytes show, or null for anything not recognised.</summary>
    public static string? Detect(ReadOnlySpan<byte> head, ReadOnlySpan<byte> tail)
    {
        if (StartsWith(head, [0x50, 0x4B, 0x03, 0x04]) || StartsWith(head, [0x50, 0x4B, 0x05, 0x06]))
        {
            return Zip;
        }

        if (StartsWith(head, [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C]))
        {
            return SevenZip;
        }

        if (StartsWith(head, [0x1F, 0x8B]))
        {
            return Gzip;
        }

        if (StartsWith(head, [0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00]))
        {
            return Xz;
        }

        if (StartsWith(head, [0x28, 0xB5, 0x2F, 0xFD]))
        {
            return Zstd;
        }

        if (StartsWith(head, "BZh"u8) && head.Length > 3 && head[3] is >= (byte)'1' and <= (byte)'9')
        {
            return Bzip2;
        }

        if (head.Length >= 263 && head.Slice(257, 5).SequenceEqual("ustar"u8))
        {
            return Tar;
        }

        if (StartsWith(head, [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1]))
        {
            return WindowsInstaller;
        }

        if (StartsWith(head, "MZ"u8) && head.Length >= 0x40)
        {
            var peOffset = BitConverter.ToInt32(head.Slice(0x3C, 4));
            if (!BitConverter.IsLittleEndian)
            {
                peOffset = System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(peOffset);
            }

            return peOffset > 0 && peOffset + 4 <= head.Length && head.Slice(peOffset, 4).SequenceEqual("PE\0\0"u8) ? WindowsExecutable : null;
        }

        if (StartsWith(head, "xar!"u8))
        {
            return MacPackage;
        }

        // UDIF: a 512-byte trailer at the very end that starts "koly".
        if (tail.Length == TailBytes && tail[..4].SequenceEqual("koly"u8))
        {
            return DiskImage;
        }

        if (StartsWith(head, [0x7F, 0x45, 0x4C, 0x46]))
        {
            return head.Length >= 11 && head[8] == (byte)'A' && head[9] == (byte)'I' && head[10] == 0x02 ? AppImage : Elf;
        }

        if (StartsWith(head, "!<arch>\ndebian-binary"u8))
        {
            return Deb;
        }

        if (StartsWith(head, [0xED, 0xAB, 0xEE, 0xDB]))
        {
            return Rpm;
        }

        return IsShellInstaller(head) ? ShellInstaller : null;
    }

    // A self-extracting installer script for a POSIX shell (makeself and the like).
    private static bool IsShellInstaller(ReadOnlySpan<byte> head)
    {
        if (!StartsWith(head, "#!"u8))
        {
            return false;
        }

        var end = head.IndexOf((byte)'\n');
        var line = Encoding.ASCII.GetString(end < 0 ? head : head[..end]).TrimEnd('\r').Trim();
        return line is "#!/bin/sh" or "#!/bin/bash" or "#!/usr/bin/env sh" or "#!/usr/bin/env bash"
            || line.StartsWith("#!/bin/sh ", StringComparison.Ordinal) || line.StartsWith("#!/bin/bash ", StringComparison.Ordinal);
    }

    private static bool StartsWith(ReadOnlySpan<byte> head, ReadOnlySpan<byte> magic) => head.StartsWith(magic);

    /// <summary>A name for a type in messages to the developer.</summary>
    public static string Describe(string? kind) => kind switch
    {
        null => "a file type Freeside doesn't accept",
        WindowsExecutable => "a Windows executable",
        WindowsInstaller => "a Windows Installer package",
        DiskImage => "a macOS disk image",
        MacPackage => "a macOS installer package",
        AppImage => "an AppImage",
        Elf => "a Linux executable",
        Deb => "a Debian package",
        Rpm => "an RPM package",
        ShellInstaller => "a shell installer",
        _ => $"a {kind} archive",
    };
}

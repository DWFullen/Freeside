using System.Text;
using Freeside.Core.Catalog;
using Freeside.Core.Uploads;

namespace Freeside.Core.Tests.Uploads;

/// <summary>Content-based type detection and the per-OS allowlist (#105).</summary>
public sealed class FileTypesTests
{
    public static TheoryData<string, byte[]> Samples => new()
    {
        { FileTypes.Zip, [0x50, 0x4B, 0x03, 0x04, 1, 2] },
        { FileTypes.Zip, [0x50, 0x4B, 0x05, 0x06, 0, 0] },
        { FileTypes.SevenZip, [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, 0] },
        { FileTypes.Gzip, [0x1F, 0x8B, 8, 0] },
        { FileTypes.Xz, [0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00, 0] },
        { FileTypes.Zstd, [0x28, 0xB5, 0x2F, 0xFD, 0] },
        { FileTypes.Bzip2, [.. "BZh9"u8, 0x31] },
        { FileTypes.WindowsInstaller, [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0] },
        { FileTypes.MacPackage, [.. "xar!"u8, 0, 0x1C] },
        { FileTypes.Elf, [0x7F, 0x45, 0x4C, 0x46, 2, 1, 1, 0, 0, 0, 0, 0] },
        { FileTypes.AppImage, [0x7F, 0x45, 0x4C, 0x46, 2, 1, 1, 0, (byte)'A', (byte)'I', 2, 0] },
        { FileTypes.Deb, [.. "!<arch>\ndebian-binary   "u8] },
        { FileTypes.Rpm, [0xED, 0xAB, 0xEE, 0xDB, 3, 0] },
        { FileTypes.ShellInstaller, [.. "#!/bin/sh\n# This script was generated using Makeself\n"u8] },
        { FileTypes.ShellInstaller, [.. "#!/usr/bin/env bash\r\necho hi\n"u8] },
    };

    [Theory]
    [MemberData(nameof(Samples))]
    public void Types_are_recognised_by_their_bytes(string kind, byte[] head) =>
        Assert.Equal(kind, FileTypes.Detect(head, head.Length >= FileTypes.TailBytes ? head.AsSpan(head.Length - FileTypes.TailBytes) : head));

    [Fact]
    public void A_windows_executable_needs_its_PE_header_not_just_MZ()
    {
        var pe = new byte[512];
        "MZ"u8.CopyTo(pe);
        BitConverter.GetBytes(0x80).CopyTo(pe, 0x3C);
        "PE\0\0"u8.CopyTo(pe.AsSpan(0x80));
        Assert.Equal(FileTypes.WindowsExecutable, FileTypes.Detect(pe, pe));

        "XX\0\0"u8.CopyTo(pe.AsSpan(0x80));
        Assert.Null(FileTypes.Detect(pe, pe));
    }

    [Fact]
    public void A_tar_has_ustar_at_257_and_a_dmg_has_koly_in_its_last_512_bytes()
    {
        var tar = new byte[1024];
        "ustar"u8.CopyTo(tar.AsSpan(257));
        Assert.Equal(FileTypes.Tar, FileTypes.Detect(tar, tar.AsSpan(tar.Length - 512)));

        var dmg = new byte[4096];
        "koly"u8.CopyTo(dmg.AsSpan(4096 - 512));
        Assert.Equal(FileTypes.DiskImage, FileTypes.Detect(dmg, dmg.AsSpan(dmg.Length - 512)));
        Assert.Null(FileTypes.Detect(dmg, dmg.AsSpan(dmg.Length - 511)));
    }

    [Theory]
    [InlineData("%PDF-1.7\n")]
    [InlineData("<html><script>")]
    [InlineData("#!/usr/bin/python3\n")]
    [InlineData("@echo off\r\n")]
    [InlineData("")]
    public void Anything_else_is_not_recognised_whatever_it_is_called(string content)
    {
        var bytes = Encoding.ASCII.GetBytes(content);
        Assert.Null(FileTypes.Detect(bytes, bytes));
    }

    [Theory]
    [InlineData(BuildOs.Windows, FileTypes.WindowsExecutable, true)]
    [InlineData(BuildOs.Windows, FileTypes.Zip, true)]
    [InlineData(BuildOs.Windows, FileTypes.DiskImage, false)]
    [InlineData(BuildOs.Windows, FileTypes.ShellInstaller, false)]
    [InlineData(BuildOs.MacOS, FileTypes.DiskImage, true)]
    [InlineData(BuildOs.MacOS, FileTypes.MacPackage, true)]
    [InlineData(BuildOs.MacOS, FileTypes.WindowsExecutable, false)]
    [InlineData(BuildOs.Linux, FileTypes.AppImage, true)]
    [InlineData(BuildOs.Linux, FileTypes.ShellInstaller, true)]
    [InlineData(BuildOs.Linux, FileTypes.Gzip, true)]
    [InlineData(BuildOs.Linux, FileTypes.WindowsInstaller, false)]
    public void Each_OS_takes_its_own_installers_and_common_archives(BuildOs os, string kind, bool allowed) =>
        Assert.Equal(allowed, FileTypes.Allowed[os].Contains(kind));
}

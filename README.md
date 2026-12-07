# NyaFs

Pure C# filesystem readers/builders and a small scripting core for working with
firmware images (kernel, ramfs/rootfs, device tree and composite containers).

## Features

- Filesystems: CPIO, TAR, EXT2/3/4, SquashFS, CramFS (LE/BE), ROMFS, FAT12/16/32,
  F2FS, JFS/JFS2, UBIFS, JFFS/JFFS2, YAFFS/YAFFS2, XFS/Minix/NTFS/HFS (read-only),
  LittleFS/SPIFFS (plugins).
- Image formats: raw/compressed kernels (including bare arm64/riscv `Image`),
  FIT, Android and all legacy uImage types, device trees, vendor containers.
- Extended attributes (xattr), Unix permissions, uid/gid and symlinks.
- Streaming image writers (`IFilesystemStreamBuilder`): every built-in filesystem
  can emit its image directly to a `Stream`; multi-volume UBI and NAND/disk
  filesystem slots are written without materialising the whole image in memory.
- `.nyapkg` packages with TAR/PAX xattrs, arch/os filtering, dependency/
  conflict/provides metadata, creation from a filesystem subtree or local
  directory, and gzip/zstd compression.
- Build-plan repacking for loaded containers: `drop` removes an element and
  rebuilds the container without it (disk/NAND/SPI slots are blanked, `0x00`
  or erased `0xFF`).
- Plugin architecture for filesystems, compressors, images and commands,
  including optional remote transports (SSH/SCP/SFTP/FTP) and services
  (SFTP/NFS/TFTP servers).

## Targets

`netstandard2.0`, `net8.0`, `net9.0`, `net10.0`.

## Usage

Reference the `NyaFs` NuGet package and use `NyaFs.Processor.ImageProcessor`,
the filesystem readers/builders, or the scripting API. See the consuming
`nyaimagetool` repository for command-line examples and manual testing notes.

## Build and test

```bash
dotnet build src/NyaFs/NyaFs.csproj -c Release
dotnet pack src/NyaFs/NyaFs.csproj -c Release -o <local-feed>
```

The full application tests live in the `nyaimagetool` repository.

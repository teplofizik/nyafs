using System;

namespace NyaFs.Filesystem.Ext2
{
    /// <summary>
    /// ext4 metadata checksum primitives (metadata_csum / metadata_csum_seed).
    ///
    /// ext4 uses CRC32C (Castagnoli, reflected polynomial 0x82F63B78) as a raw update
    /// function: the caller supplies the initial value and no final xor is applied
    /// (ext4_chksum / ext2fs_crc32c_le). The per-filesystem seed is either
    /// s_checksum_seed (when the csum_seed feature is set) or crc32c(~0, s_uuid).
    /// </summary>
    internal static class ExtChecksum
    {
        private const uint POLY = 0x82F63B78;
        private const uint INIT = 0xFFFFFFFF;

        private static readonly uint[] Table = BuildTable();

        private static uint[] BuildTable()
        {
            var Res = new uint[256];

            for (uint I = 0; I < 256; I++)
            {
                uint C = I;
                for (int B = 0; B < 8; B++)
                    C = ((C & 1) != 0) ? ((C >> 1) ^ POLY) : (C >> 1);

                Res[I] = C;
            }

            return Res;
        }

        /// <summary>Raw crc32c update over a buffer (no final xor).</summary>
        public static uint Update(uint Crc, byte[] Data, int Offset, int Length)
        {
            for (int I = 0; I < Length; I++)
                Crc = (Crc >> 8) ^ Table[(Crc ^ Data[Offset + I]) & 0xFF];

            return Crc;
        }

        public static uint Update(uint Crc, byte[] Data) => Update(Crc, Data, 0, Data.Length);

        /// <summary>crc32c over a little-endian u32 (group number, inode number, generation).</summary>
        public static uint UpdateLe32(uint Crc, uint Value)
        {
            var Buffer = new byte[4];
            Buffer[0] = (byte)Value;
            Buffer[1] = (byte)(Value >> 8);
            Buffer[2] = (byte)(Value >> 16);
            Buffer[3] = (byte)(Value >> 24);

            return Update(Crc, Buffer);
        }

        /// <summary>crc32c over a little-endian u64 (xattr block number).</summary>
        public static uint UpdateLe64(uint Crc, ulong Value)
        {
            var Buffer = new byte[8];
            for (int I = 0; I < 8; I++)
                Buffer[I] = (byte)(Value >> (I * 8));

            return Update(Crc, Buffer);
        }

        /// <summary>Default seed: crc32c(~0, s_uuid) as used when metadata_csum_seed is off.</summary>
        public static uint Seed(byte[] Uuid) => Update(INIT, Uuid, 0, Uuid.Length);

        /// <summary>Superblock checksum: crc32c(~0, sb[0..s_checksum)), no per-fs seed.</summary>
        public static uint Superblock(byte[] Superblock, int Length) => Update(INIT, Superblock, 0, Length);
    }
}

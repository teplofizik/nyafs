using System;

namespace NyaFs.Filesystem.Ext2
{
    /// <summary>
    /// ext4 directory hashes (dx_hash): the legacy algorithm, HALF_MD4 and TEA, byte for byte
    /// compatible with the kernel's ext4fs_dirhash() and e2fsprogs' ext2fs_dirhash().
    ///
    /// The on-disk s_def_hash_version values are EXT2_HASH_LEGACY (0), EXT2_HASH_HALF_MD4 (1)
    /// and EXT2_HASH_TEA (2). s_flags bit EXT2_FLAGS_UNSIGNED_HASH selects the unsigned byte
    /// variant; otherwise the signed char variant is used (the historical default).
    ///
    /// Only the 32-bit hash is needed for the htree index blocks; the minor hash is skipped.
    /// </summary>
    internal static class ExtDirectoryHash
    {
        /// <summary>HALF_MD4 round constants (e2fsprogs K1/K2/K3).</summary>
        private const uint K1 = 0;
        private const uint K2 = 0x5A827999;
        private const uint K3 = 0x6ED9EBA1;

        private const uint TEA_DELTA = 0x9E3779B9;

        /// <summary>
        /// MD4 initial state. Used when s_hash_seed is all zeroes (both the kernel and e2fsprogs
        /// treat an all-zero seed as "use the default").
        /// </summary>
        private static readonly uint[] DefaultSeed = { 0x67452301, 0xEFCDAB89, 0x98BADCFE, 0x10325476 };

        /// <summary>
        /// Hash a directory entry name. <paramref name="Version"/> is the on-disk
        /// s_def_hash_version / dx_root_info.hash_version.
        /// </summary>
        public static uint Hash(byte[] Name, uint[] Seed, uint Version, bool Unsigned)
        {
            var Buf = new uint[4];

            if ((Seed != null) && ((Seed[0] | Seed[1] | Seed[2] | Seed[3]) != 0))
                Array.Copy(Seed, Buf, 4);
            else
                Array.Copy(DefaultSeed, Buf, 4);

            switch (Version)
            {
                case 0:
                    return DxHackHash(Name, Unsigned) & ~1u;

                case 1:
                    {
                        var In = new uint[8];
                        int Offset = 0;
                        int Left = Name.Length;

                        while (Left > 0)
                        {
                            Str2HashBuf(Name, Offset, Math.Min(Left, 32), In, 8, Unsigned);
                            HalfMd4(Buf, In);
                            Offset += 32;
                            Left -= 32;
                        }

                        return Buf[1] & ~1u;
                    }

                case 2:
                    {
                        var In = new uint[4];
                        int Offset = 0;
                        int Left = Name.Length;

                        while (Left > 0)
                        {
                            Str2HashBuf(Name, Offset, Math.Min(Left, 16), In, 4, Unsigned);
                            Tea(Buf, In);
                            Offset += 16;
                            Left -= 16;
                        }

                        return Buf[0] & ~1u;
                    }

                default:
                    return 0;
            }
        }

        /// <summary>
        /// The pre-MD4 "legacy" hash (dx_hack_hash).
        /// </summary>
        private static uint DxHackHash(byte[] Name, bool Unsigned)
        {
            uint Hash, Hash0 = 0x12A3FE2D, Hash1 = 0x37ABE8F9;

            for (int i = 0; i < Name.Length; i++)
            {
                int C = Unsigned ? Name[i] : (sbyte)Name[i];
                Hash = unchecked(Hash1 + (Hash0 ^ (uint)(C * 7152373)));

                if ((Hash & 0x80000000) != 0)
                    Hash = unchecked(Hash - 0x7FFFFFFF);

                Hash1 = Hash0;
                Hash0 = Hash;
            }

            return Hash0 << 1;
        }

        /// <summary>
        /// Pack up to num*4 name bytes plus the length salt into num dwords.
        /// </summary>
        private static void Str2HashBuf(byte[] Msg, int Offset, int Len, uint[] Buf, int Num, bool Unsigned)
        {
            uint Pad = (uint)Len | ((uint)Len << 8);
            Pad |= Pad << 16;

            uint Val = Pad;
            int Count = (Len > Num * 4) ? Num * 4 : Len;
            int Out = 0;

            for (int i = 0; i < Count; i++)
            {
                int C = Unsigned ? Msg[Offset + i] : (sbyte)Msg[Offset + i];

                Val = unchecked((uint)C + (Val << 8));

                if ((i % 4) == 3)
                {
                    Buf[Out++] = Val;
                    Val = Pad;
                    Num--;
                }
            }

            if (--Num >= 0)
                Buf[Out++] = Val;

            while (--Num >= 0)
                Buf[Out++] = Pad;
        }

        private static uint F(uint X, uint Y, uint Z) => Z ^ (X & (Y ^ Z));
        private static uint G(uint X, uint Y, uint Z) => (X & Y) + (((X ^ Y) & Z));
        private static uint H(uint X, uint Y, uint Z) => X ^ Y ^ Z;

        private static uint Rotl(uint Value, int Shift) => (Value << Shift) | (Value >> (32 - Shift));

        /// <summary>
        /// Basic cut-down MD4 transform (only the 32 bits used by the directory hash).
        /// </summary>
        private static void HalfMd4(uint[] Buf, uint[] In)
        {
            uint A = Buf[0], B = Buf[1], C = Buf[2], D = Buf[3];

            // Round 1
            A = Rotl(unchecked(A + F(B, C, D) + In[0] + K1), 3);
            D = Rotl(unchecked(D + F(A, B, C) + In[1] + K1), 7);
            C = Rotl(unchecked(C + F(D, A, B) + In[2] + K1), 11);
            B = Rotl(unchecked(B + F(C, D, A) + In[3] + K1), 19);
            A = Rotl(unchecked(A + F(B, C, D) + In[4] + K1), 3);
            D = Rotl(unchecked(D + F(A, B, C) + In[5] + K1), 7);
            C = Rotl(unchecked(C + F(D, A, B) + In[6] + K1), 11);
            B = Rotl(unchecked(B + F(C, D, A) + In[7] + K1), 19);

            // Round 2
            A = Rotl(unchecked(A + G(B, C, D) + In[1] + K2), 3);
            D = Rotl(unchecked(D + G(A, B, C) + In[3] + K2), 5);
            C = Rotl(unchecked(C + G(D, A, B) + In[5] + K2), 9);
            B = Rotl(unchecked(B + G(C, D, A) + In[7] + K2), 13);
            A = Rotl(unchecked(A + G(B, C, D) + In[0] + K2), 3);
            D = Rotl(unchecked(D + G(A, B, C) + In[2] + K2), 5);
            C = Rotl(unchecked(C + G(D, A, B) + In[4] + K2), 9);
            B = Rotl(unchecked(B + G(C, D, A) + In[6] + K2), 13);

            // Round 3
            A = Rotl(unchecked(A + H(B, C, D) + In[3] + K3), 3);
            D = Rotl(unchecked(D + H(A, B, C) + In[7] + K3), 9);
            C = Rotl(unchecked(C + H(D, A, B) + In[2] + K3), 11);
            B = Rotl(unchecked(B + H(C, D, A) + In[6] + K3), 15);
            A = Rotl(unchecked(A + H(B, C, D) + In[1] + K3), 3);
            D = Rotl(unchecked(D + H(A, B, C) + In[5] + K3), 9);
            C = Rotl(unchecked(C + H(D, A, B) + In[0] + K3), 11);
            B = Rotl(unchecked(B + H(C, D, A) + In[4] + K3), 15);

            Buf[0] = unchecked(Buf[0] + A);
            Buf[1] = unchecked(Buf[1] + B);
            Buf[2] = unchecked(Buf[2] + C);
            Buf[3] = unchecked(Buf[3] + D);
        }

        /// <summary>
        /// TEA in a Davis-Meyer construction.
        /// </summary>
        private static void Tea(uint[] Buf, uint[] In)
        {
            uint Sum = 0;
            uint B0 = Buf[0], B1 = Buf[1];
            uint A = In[0], B = In[1], C = In[2], D = In[3];
            int N = 16;

            do
            {
                Sum = unchecked(Sum + TEA_DELTA);
                B0 = unchecked(B0 + (((B1 << 4) + A) ^ (B1 + Sum) ^ ((B1 >> 5) + B)));
                B1 = unchecked(B1 + (((B0 << 4) + C) ^ (B0 + Sum) ^ ((B0 >> 5) + D)));
            } while (--N != 0);

            Buf[0] = unchecked(Buf[0] + B0);
            Buf[1] = unchecked(Buf[1] + B1);
        }
    }
}

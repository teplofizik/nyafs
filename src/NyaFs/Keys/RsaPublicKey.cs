using System;
using System.Collections.Generic;
using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace NyaFs.Keys
{
    public enum RsaKeyFormat
    {
        Auto,
        Pem,
        Der,
        SubjectPublicKeyInfo,
        Pkcs1,
        PublicKeyBlob,
        HardwareBlob
    }

    public enum RsaPadding
    {
        Pkcs1,
        Pss
    }

    /// <summary>
    /// RSA public key decoding/encoding and signature verification.
    ///
    /// Supported encodings:
    /// - PEM/DER SubjectPublicKeyInfo (`BEGIN PUBLIC KEY`)
    /// - PEM/DER PKCS#1 (`BEGIN RSA PUBLIC KEY`)
    /// - X.509 certificate (`BEGIN CERTIFICATE`)
    /// - Windows PUBLICKEYBLOB (`RSA1` magic; TP-Link vendor keys)
    /// - secure-boot "hardware" blob: nwords | n0inv | N | RR | E (DJI/FIT style)
    /// - base64 text of any of the binary forms
    /// </summary>
    public static class RsaPublicKey
    {
        private static readonly byte[] RsaAlgorithmOid =
        {
            0x06, 0x09, 0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 0x01, 0x01, 0x01
        };

        public static bool TryParse(byte[] Data, out RSAParameters Parameters, out string Error) =>
            TryParse(Data, null, out Parameters, out Error);

        public static bool TryParse(byte[] Data, string Format, out RSAParameters Parameters, out string Error)
        {
            Parameters = new RSAParameters();
            Error = null;

            if ((Data == null) || (Data.Length == 0))
            {
                Error = "key data is empty";
                return false;
            }

            RsaKeyFormat Parsed;
            if (!TryParseFormat(Format, out Parsed, out Error))
                return false;

            if (Parsed == RsaKeyFormat.Auto)
            {
                if (TryParseAuto(Data, out Parameters, out Error))
                    return true;

                if (LooksLikeBase64(Data))
                {
                    try
                    {
                        var Decoded = Convert.FromBase64String(Encoding.ASCII.GetString(Data).Trim());
                        return TryParseAuto(Decoded, out Parameters, out Error);
                    }
                    catch
                    {
                    }
                }

                return false;
            }

            switch (Parsed)
            {
                case RsaKeyFormat.Pem:
                    return TryParsePem(Data, out Parameters, out Error);
                case RsaKeyFormat.Der:
                    return TryParseDer(Data, out Parameters, out Error);
                case RsaKeyFormat.SubjectPublicKeyInfo:
                    return TryParseSubjectPublicKeyInfo(Data, out Parameters, out Error);
                case RsaKeyFormat.Pkcs1:
                    return TryParsePkcs1(Data, out Parameters, out Error);
                case RsaKeyFormat.PublicKeyBlob:
                    return TryParsePublicKeyBlob(Data, out Parameters, out Error);
                default:
                    return TryParseHardwareBlob(Data, out Parameters, out Error);
            }
        }

        public static bool TryParseFormat(string Format, out RsaKeyFormat Parsed, out string Error)
        {
            Error = null;
            Parsed = RsaKeyFormat.Auto;

            if (String.IsNullOrWhiteSpace(Format) ||
                String.Equals(Format, "auto", StringComparison.OrdinalIgnoreCase))
                return true;

            var Normalized = Format.Trim().ToLowerInvariant().Replace("-", "").Replace("_", "");
            switch (Normalized)
            {
                case "pem": Parsed = RsaKeyFormat.Pem; return true;
                case "der": Parsed = RsaKeyFormat.Der; return true;
                case "spki":
                case "subjectpublickeyinfo": Parsed = RsaKeyFormat.SubjectPublicKeyInfo; return true;
                case "pkcs1": Parsed = RsaKeyFormat.Pkcs1; return true;
                case "blob":
                case "publickeyblob":
                case "windows": Parsed = RsaKeyFormat.PublicKeyBlob; return true;
                case "hw":
                case "hardware":
                case "hardwareblob":
                case "rom": Parsed = RsaKeyFormat.HardwareBlob; return true;
                default:
                    Error = "unknown RSA key format '" + Format + "'";
                    return false;
            }
        }

        public static byte[] EncodePkcs1(RSAParameters Parameters)
        {
            Validate(Parameters);
            var Modulus = DerInteger(Parameters.Modulus);
            var Exponent = DerInteger(Parameters.Exponent);
            var Content = Concat(Modulus, Exponent);
            return Tlv(0x30, Content);
        }

        public static byte[] EncodeSubjectPublicKeyInfo(RSAParameters Parameters)
        {
            Validate(Parameters);
            var Pkcs1 = EncodePkcs1(Parameters);
            var Algorithm = Tlv(0x30, Concat(RsaAlgorithmOid, new byte[] { 0x05, 0x00 }));
            var BitString = Tlv(0x03, Concat(new byte[] { 0x00 }, Pkcs1));
            return Tlv(0x30, Concat(Algorithm, BitString));
        }

        public static byte[] EncodePublicKeyBlob(RSAParameters Parameters)
        {
            Validate(Parameters);
            var Modulus = Parameters.Modulus;
            var Blob = new byte[20 + Modulus.Length];
            Blob[0] = 0x06;
            Blob[1] = 0x02;
            Blob[5] = 0x24;
            Encoding.ASCII.GetBytes("RSA1").CopyTo(Blob, 8);
            WriteLe32(Blob, 12, (uint)(Modulus.Length * 8));
            WriteLe32(Blob, 16, ToUInt32(Parameters.Exponent));

            for (var I = 0; I < Modulus.Length; I++)
                Blob[20 + I] = Modulus[Modulus.Length - 1 - I];

            return Blob;
        }

        public static string Fingerprint(RSAParameters Parameters) =>
            FileKeyStore.Fingerprint(EncodeSubjectPublicKeyInfo(Parameters));

        public static bool TryGetParameters(KeyRecord Record, out RSAParameters Parameters, out string Error)
        {
            Parameters = new RSAParameters();
            Error = null;

            if (Record == null)
            {
                Error = "key profile is not specified";
                return false;
            }

            if ((Record.PublicKey != null) && (Record.PublicKey.Length > 0) &&
                TryParse(Record.PublicKey, null, out Parameters, out Error))
                return true;

            if ((Record.Certificate != null) && (Record.Certificate.Length > 0))
            {
                if (TryParseCertificate(Record.Certificate, out Parameters, out Error))
                    return true;
            }

            Error = "key profile '" + Record.Id + "' has no usable RSA public key";
            return false;
        }

        public static bool Verify(KeyRecord Record, byte[] Data, byte[] Signature,
            string Hash, string Padding, out string Error)
        {
            Error = null;

            RSAParameters Parameters;
            if (!TryGetParameters(Record, out Parameters, out Error))
                return false;

            var HashName = ResolveHash(String.IsNullOrWhiteSpace(Hash) ? Record.Hash : Hash, out Error);
            if (HashName == null)
                return false;

            RsaPadding PaddingValue;
            var PaddingText = String.IsNullOrWhiteSpace(Padding) ? Record.Padding : Padding;
            if (!TryParsePadding(PaddingText, out PaddingValue, out Error))
                return false;

            return Verify(Parameters, HashName.Value, Data, Signature, PaddingValue, out Error);
        }

        public static bool Verify(RSAParameters Parameters, HashAlgorithmName Hash, byte[] Data,
            byte[] Signature, RsaPadding Padding, out string Error)
        {
            Error = null;

            var Digest = ComputeHash(Hash, Data ?? Array.Empty<byte>(), out Error);
            if (Digest == null)
                return false;

            return VerifyDigest(Parameters, Hash, Digest, Signature, Padding, out Error);
        }

        public static bool VerifyDigest(RSAParameters Parameters, HashAlgorithmName Hash, byte[] Digest,
            byte[] Signature, RsaPadding Padding, out string Error)
        {
            Error = null;

            if (!Validate(Parameters, out Error))
                return false;
            if ((Digest == null) || (Digest.Length == 0))
            {
                Error = "digest is empty";
                return false;
            }
            if ((Signature == null) || (Signature.Length != Parameters.Modulus.Length))
            {
                Error = "signature size does not match RSA modulus";
                return false;
            }

            var N = FromBigEndian(Parameters.Modulus);
            var E = FromBigEndian(Parameters.Exponent);
            var S = FromBigEndian(Signature);
            if ((N <= BigInteger.Zero) || (E <= BigInteger.Zero) || (S >= N))
            {
                Error = "invalid RSA key or signature value";
                return false;
            }

            var Encoded = ToBigEndian(BigInteger.ModPow(S, E, N), Parameters.Modulus.Length);
            if (Encoded == null)
            {
                Error = "RSA signature value out of range";
                return false;
            }

            return (Padding == RsaPadding.Pss)
                ? VerifyPss(Encoded, Digest, Hash, GetBitLength(Parameters.Modulus), out Error)
                : VerifyPkcs1(Encoded, Digest, Hash, out Error);
        }

        public static HashAlgorithmName? ResolveHash(string Name, out string Error)
        {
            Error = null;
            if (String.IsNullOrWhiteSpace(Name))
                return HashAlgorithmName.SHA256;

            switch (Name.Trim().ToLowerInvariant().Replace("-", ""))
            {
                case "sha1": return HashAlgorithmName.SHA1;
                case "sha256": return HashAlgorithmName.SHA256;
                case "sha384": return HashAlgorithmName.SHA384;
                case "sha512": return HashAlgorithmName.SHA512;
                default:
                    Error = "unsupported hash algorithm '" + Name + "'";
                    return null;
            }
        }

        public static bool TryParsePadding(string Name, out RsaPadding Padding, out string Error)
        {
            Error = null;
            Padding = RsaPadding.Pkcs1;

            if (String.IsNullOrWhiteSpace(Name))
                return true;

            switch (Name.Trim().ToLowerInvariant().Replace("-", ""))
            {
                case "pkcs1":
                case "pkcs1v15":
                case "v15": Padding = RsaPadding.Pkcs1; return true;
                case "pss": Padding = RsaPadding.Pss; return true;
                default:
                    Error = "unsupported RSA padding '" + Name + "'";
                    return false;
            }
        }

        // ------------------------------------------------------------ detection

        private static bool TryParseAuto(byte[] Data, out RSAParameters Parameters, out string Error)
        {
            Parameters = new RSAParameters();
            Error = null;

            if (HasPemMarker(Data))
                return TryParsePem(Data, out Parameters, out Error);

            if (IsPublicKeyBlob(Data))
                return TryParsePublicKeyBlob(Data, out Parameters, out Error);

            if (IsHardwareBlob(Data))
                return TryParseHardwareBlob(Data, out Parameters, out Error);

            if ((Data.Length > 0) && (Data[0] == 0x30))
            {
                if (TryParseSubjectPublicKeyInfo(Data, out Parameters, out Error))
                    return true;
                if (TryParsePkcs1(Data, out Parameters, out Error))
                    return true;
                if (TryParseCertificate(Data, out Parameters, out Error))
                    return true;
            }

            Error = "unsupported RSA public key encoding";
            return false;
        }

        private static bool HasPemMarker(byte[] Data) =>
            (Data != null) && (Data.Length > 11) &&
            (Encoding.ASCII.GetString(Data, 0, Math.Min(Data.Length, 32)).IndexOf("-----BEGIN", StringComparison.Ordinal) >= 0);

        private static bool LooksLikeBase64(byte[] Data)
        {
            if ((Data == null) || (Data.Length < 16))
                return false;

            var Count = 0;
            foreach (var B in Data)
            {
                if ((B == ' ') || (B == '\r') || (B == '\n') || (B == '\t'))
                    continue;
                var IsBase64 = (B >= 'A' && B <= 'Z') || (B >= 'a' && B <= 'z') ||
                    (B >= '0' && B <= '9') || (B == '+') || (B == '/') || (B == '=');
                if (!IsBase64)
                    return false;
                Count++;
            }

            return (Count > 0) && ((Count % 4) == 0);
        }

        private static bool IsPublicKeyBlob(byte[] Data) =>
            (Data != null) && (Data.Length >= 20) &&
            (Data[8] == (byte)'R') && (Data[9] == (byte)'S') &&
            (Data[10] == (byte)'A') && (Data[11] == (byte)'1');

        private static bool IsHardwareBlob(byte[] Data)
        {
            if ((Data == null) || (Data.Length < 12))
                return false;

            var Words = ReadLe32(Data, 0);
            if ((Words < 16) || (Words > 512))
                return false;
            if (Data.Length != 12 + Words * 8)
                return false;

            var N0 = ReadLe32(Data, 8);
            var N0Inv = ReadLe32(Data, 4);
            return (uint)(N0 * N0Inv) == 0xFFFFFFFFu;
        }

        // ------------------------------------------------------------ formats

        private static bool TryParsePem(byte[] Data, out RSAParameters Parameters, out string Error)
        {
            Parameters = new RSAParameters();
            Error = null;

            var Text = Encoding.ASCII.GetString(Data);
            var Begin = Text.IndexOf("-----BEGIN ", StringComparison.Ordinal);
            if (Begin < 0)
            {
                Error = "PEM header is missing";
                return false;
            }

            var LabelStart = Begin + "-----BEGIN ".Length;
            var LabelEnd = Text.IndexOf("-----", LabelStart, StringComparison.Ordinal);
            if (LabelEnd < 0)
            {
                Error = "PEM label is not terminated";
                return false;
            }

            var Label = Text.Substring(LabelStart, LabelEnd - LabelStart).Trim();
            var EndMarker = "-----END " + Label + "-----";
            var End = Text.IndexOf(EndMarker, LabelEnd, StringComparison.Ordinal);
            if (End < 0)
            {
                Error = "PEM footer is missing";
                return false;
            }

            var BodyStart = Text.IndexOf('\n', LabelEnd);
            if (BodyStart < 0)
                BodyStart = Text.IndexOf('\r', LabelEnd);
            if (BodyStart < 0)
            {
                Error = "PEM body is missing";
                return false;
            }

            var Body = Text.Substring(BodyStart + 1, End - BodyStart - 1)
                .Replace("\r", "").Replace("\n", "").Replace(" ", "").Replace("\t", "");

            byte[] Der;
            try
            {
                Der = Convert.FromBase64String(Body);
            }
            catch (FormatException)
            {
                Error = "PEM body is not valid base64";
                return false;
            }

            if (String.Equals(Label, "CERTIFICATE", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(Label, "X509 CERTIFICATE", StringComparison.OrdinalIgnoreCase))
                return TryParseCertificate(Der, out Parameters, out Error);

            if (String.Equals(Label, "RSA PUBLIC KEY", StringComparison.OrdinalIgnoreCase))
                return TryParsePkcs1(Der, out Parameters, out Error);

            return TryParseSubjectPublicKeyInfo(Der, out Parameters, out Error);
        }

        private static bool TryParseDer(byte[] Data, out RSAParameters Parameters, out string Error)
        {
            Parameters = new RSAParameters();
            Error = null;

            if (TryParseSubjectPublicKeyInfo(Data, out Parameters, out Error))
                return true;
            if (TryParsePkcs1(Data, out Parameters, out Error))
                return true;
            return TryParseCertificate(Data, out Parameters, out Error);
        }

        private static bool TryParseSubjectPublicKeyInfo(byte[] Data, out RSAParameters Parameters, out string Error)
        {
            Parameters = new RSAParameters();
            Error = null;

            int Offset = 0;
            int Tag, Content, Length;
            if (!ReadTlv(Data, ref Offset, out Tag, out Content, out Length) || (Tag != 0x30))
            {
                Error = "SPKI is not a DER sequence";
                return false;
            }

            var End = Content + Length;
            var Position = Content;

            int AlgorithmTag, AlgorithmContent, AlgorithmLength;
            if (!ReadTlv(Data, ref Position, out AlgorithmTag, out AlgorithmContent, out AlgorithmLength) ||
                (AlgorithmTag != 0x30))
            {
                Error = "SPKI algorithm identifier is missing";
                return false;
            }

            var AlgorithmEnd = AlgorithmContent + AlgorithmLength;
            var OidPosition = AlgorithmContent;
            int OidTag, OidContent, OidLength;
            if (!ReadTlv(Data, ref OidPosition, out OidTag, out OidContent, out OidLength) ||
                (OidTag != 0x06) || (OidLength != RsaAlgorithmOid.Length - 2) ||
                !Match(Data, OidContent, RsaAlgorithmOid, 2, OidLength))
            {
                Error = "SPKI algorithm is not RSA";
                return false;
            }

            Position = AlgorithmEnd;
            int BitTag, BitContent, BitLength;
            if (!ReadTlv(Data, ref Position, out BitTag, out BitContent, out BitLength) ||
                (BitTag != 0x03) || (BitLength < 1) || (Data[BitContent] != 0))
            {
                Error = "SPKI public key bit string is missing";
                return false;
            }

            var Inner = new byte[BitLength - 1];
            Buffer.BlockCopy(Data, BitContent + 1, Inner, 0, Inner.Length);
            return TryParsePkcs1(Inner, out Parameters, out Error);
        }

        private static bool TryParsePkcs1(byte[] Data, out RSAParameters Parameters, out string Error)
        {
            Parameters = new RSAParameters();
            Error = null;

            int Offset = 0;
            int Tag, Content, Length;
            if (!ReadTlv(Data, ref Offset, out Tag, out Content, out Length) || (Tag != 0x30))
            {
                Error = "PKCS#1 key is not a DER sequence";
                return false;
            }

            var Position = Content;
            int ModulusTag, ModulusContent, ModulusLength;
            if (!ReadTlv(Data, ref Position, out ModulusTag, out ModulusContent, out ModulusLength) ||
                (ModulusTag != 0x02))
            {
                Error = "PKCS#1 modulus is missing";
                return false;
            }

            int ExponentTag, ExponentContent, ExponentLength;
            if (!ReadTlv(Data, ref Position, out ExponentTag, out ExponentContent, out ExponentLength) ||
                (ExponentTag != 0x02))
            {
                Error = "PKCS#1 exponent is missing";
                return false;
            }

            Parameters.Modulus = TrimUnsigned(Data, ModulusContent, ModulusLength);
            Parameters.Exponent = TrimUnsigned(Data, ExponentContent, ExponentLength);
            return Validate(Parameters, out Error);
        }

        private static bool TryParseCertificate(byte[] Data, out RSAParameters Parameters, out string Error)
        {
            Parameters = new RSAParameters();
            Error = null;

            try
            {
                var Certificate = new X509Certificate2(Data);
                var Oid = Certificate.PublicKey.Oid;
                if ((Oid == null) || (Oid.Value != "1.2.840.113549.1.1.1"))
                {
                    Error = "certificate key is not RSA";
                    return false;
                }

                var Raw = Certificate.PublicKey.EncodedKeyValue.RawData;
                if ((Raw != null) && TryParsePkcs1(Raw, out Parameters, out Error))
                    return true;

#if !NETSTANDARD2_0
                using (var Rsa = Certificate.GetRSAPublicKey())
                {
                    if (Rsa != null)
                    {
                        Parameters = Rsa.ExportParameters(false);
                        return Validate(Parameters, out Error);
                    }
                }
#endif
            }
            catch (Exception E)
            {
                Error = "cannot parse certificate: " + E.Message;
                return false;
            }

            Error = "certificate does not contain an RSA public key";
            return false;
        }

        private static bool TryParsePublicKeyBlob(byte[] Data, out RSAParameters Parameters, out string Error)
        {
            Parameters = new RSAParameters();
            Error = null;

            if (!IsPublicKeyBlob(Data))
            {
                Error = "PUBLICKEYBLOB RSA1 magic is missing";
                return false;
            }

            var Bits = ReadLe32(Data, 12);
            var Size = (int)(Bits / 8);
            if ((Size <= 0) || (Data.Length < 20 + Size))
            {
                Error = "PUBLICKEYBLOB modulus is truncated";
                return false;
            }

            var Modulus = new byte[Size];
            for (var I = 0; I < Size; I++)
                Modulus[I] = Data[20 + Size - 1 - I];

            Parameters.Modulus = TrimLeadingZeros(Modulus);
            Parameters.Exponent = ToBeBytes(ReadLe32(Data, 16));
            return Validate(Parameters, out Error);
        }

        private static bool TryParseHardwareBlob(byte[] Data, out RSAParameters Parameters, out string Error)
        {
            Parameters = new RSAParameters();
            Error = null;

            if (!IsHardwareBlob(Data))
            {
                Error = "hardware RSA blob layout is invalid";
                return false;
            }

            var Words = (int)ReadLe32(Data, 0);
            var Size = Words * 4;
            var Modulus = new byte[Size];

            for (var I = 0; I < Words; I++)
            {
                var Word = ReadLe32(Data, 8 + I * 4);
                var Destination = Size - 4 - I * 4;
                Modulus[Destination + 0] = (byte)(Word >> 24);
                Modulus[Destination + 1] = (byte)(Word >> 16);
                Modulus[Destination + 2] = (byte)(Word >> 8);
                Modulus[Destination + 3] = (byte)Word;
            }

            Parameters.Modulus = TrimLeadingZeros(Modulus);
            Parameters.Exponent = ToBeBytes(ReadLe32(Data, 8 + Size * 2));
            return Validate(Parameters, out Error);
        }

        // ------------------------------------------------------------ verification

        private static bool VerifyPkcs1(byte[] Encoded, byte[] Digest, HashAlgorithmName Hash, out string Error)
        {
            Error = null;

            var Prefix = DigestInfoPrefix(Hash);
            if (Prefix == null)
            {
                Error = "unsupported hash algorithm for PKCS#1 v1.5";
                return false;
            }

            if (Encoded.Length < Prefix.Length + Digest.Length + 11)
            {
                Error = "encoded message is too short";
                return false;
            }
            if ((Encoded[0] != 0x00) || (Encoded[1] != 0x01))
            {
                Error = "PKCS#1 v1.5 block header is invalid";
                return false;
            }

            var Position = 2;
            while ((Position < Encoded.Length) && (Encoded[Position] == 0xFF))
                Position++;

            if ((Position < 10) || (Position >= Encoded.Length) || (Encoded[Position] != 0x00))
            {
                Error = "PKCS#1 v1.5 padding is invalid";
                return false;
            }

            Position++;
            if (Encoded.Length - Position != Prefix.Length + Digest.Length)
            {
                Error = "PKCS#1 v1.5 digest length does not match";
                return false;
            }
            if (!Match(Encoded, Position, Prefix, 0, Prefix.Length) ||
                !Match(Encoded, Position + Prefix.Length, Digest, 0, Digest.Length))
            {
                Error = "signature does not match the message";
                return false;
            }

            return true;
        }

        private static bool VerifyPss(byte[] Encoded, byte[] Digest, HashAlgorithmName Hash,
            int ModulusBits, out string Error)
        {
            Error = null;

            var HashLength = Digest.Length;
            var EmBits = ModulusBits - 1;
            var EmLength = (EmBits + 7) / 8;

            if (EmLength < Encoded.Length)
            {
                var Trimmed = new byte[EmLength];
                Buffer.BlockCopy(Encoded, Encoded.Length - EmLength, Trimmed, 0, EmLength);
                Encoded = Trimmed;
            }

            if (Encoded.Length < HashLength + 2)
            {
                Error = "PSS encoded message is too short";
                return false;
            }
            if (Encoded[Encoded.Length - 1] != 0xBC)
            {
                Error = "PSS trailer is invalid";
                return false;
            }

            var DbLength = Encoded.Length - HashLength - 1;
            var Db = new byte[DbLength];
            var H = new byte[HashLength];
            Buffer.BlockCopy(Encoded, 0, Db, 0, DbLength);
            Buffer.BlockCopy(Encoded, DbLength, H, 0, HashLength);

            var DbMask = Mgf1(H, DbLength, Hash);
            if (DbMask == null)
            {
                Error = "PSS mask generation failed";
                return false;
            }

            for (var I = 0; I < DbLength; I++)
                Db[I] ^= DbMask[I];

            var UnusedBits = 8 * Encoded.Length - EmBits;
            if (UnusedBits > 0)
                Db[0] &= (byte)(0xFF >> UnusedBits);

            var Position = 0;
            while ((Position < DbLength) && (Db[Position] == 0))
                Position++;

            if ((Position >= DbLength) || (Db[Position] != 0x01))
            {
                Error = "PSS padding is invalid";
                return false;
            }

            var SaltLength = DbLength - Position - 1;
            var Salt = new byte[SaltLength];
            Buffer.BlockCopy(Db, Position + 1, Salt, 0, SaltLength);

            var Prime = new byte[8 + HashLength + SaltLength];
            Buffer.BlockCopy(Digest, 0, Prime, 8, HashLength);
            Buffer.BlockCopy(Salt, 0, Prime, 8 + HashLength, SaltLength);

            var Expected = ComputeHash(Hash, Prime, out Error);
            if (Expected == null)
                return false;

            if (!Match(H, 0, Expected, 0, HashLength))
            {
                Error = "signature does not match the message";
                return false;
            }

            return true;
        }

        private static byte[] Mgf1(byte[] Seed, int Length, HashAlgorithmName Hash)
        {
            var Result = new byte[Length];
            var Position = 0;
            uint Counter = 0;

            while (Position < Length)
            {
                var Block = new byte[Seed.Length + 4];
                Buffer.BlockCopy(Seed, 0, Block, 0, Seed.Length);
                Block[Seed.Length + 0] = (byte)(Counter >> 24);
                Block[Seed.Length + 1] = (byte)(Counter >> 16);
                Block[Seed.Length + 2] = (byte)(Counter >> 8);
                Block[Seed.Length + 3] = (byte)Counter;

                string HashError;
                var Digest = ComputeHash(Hash, Block, out HashError);
                if (Digest == null)
                    return null;

                var Copy = Math.Min(Digest.Length, Length - Position);
                Buffer.BlockCopy(Digest, 0, Result, Position, Copy);
                Position += Copy;
                Counter++;
            }

            return Result;
        }

        private static byte[] DigestInfoPrefix(HashAlgorithmName Hash)
        {
            if (Hash == HashAlgorithmName.SHA1)
                return new byte[] { 0x30, 0x21, 0x30, 0x09, 0x06, 0x05, 0x2B, 0x0E, 0x03, 0x02, 0x1A, 0x05, 0x00, 0x04, 0x14 };
            if (Hash == HashAlgorithmName.SHA256)
                return new byte[] { 0x30, 0x31, 0x30, 0x0D, 0x06, 0x09, 0x60, 0x86, 0x48, 0x01, 0x65, 0x03, 0x04, 0x02, 0x01, 0x05, 0x00, 0x04, 0x20 };
            if (Hash == HashAlgorithmName.SHA384)
                return new byte[] { 0x30, 0x41, 0x30, 0x0D, 0x06, 0x09, 0x60, 0x86, 0x48, 0x01, 0x65, 0x03, 0x04, 0x02, 0x02, 0x05, 0x00, 0x04, 0x30 };
            if (Hash == HashAlgorithmName.SHA512)
                return new byte[] { 0x30, 0x51, 0x30, 0x0D, 0x06, 0x09, 0x60, 0x86, 0x48, 0x01, 0x65, 0x03, 0x04, 0x02, 0x03, 0x05, 0x00, 0x04, 0x40 };
            return null;
        }

        private static byte[] ComputeHash(HashAlgorithmName Hash, byte[] Data, out string Error)
        {
            Error = null;

            try
            {
                using (var Algorithm = CreateHash(Hash))
                {
                    if (Algorithm == null)
                    {
                        Error = "unsupported hash algorithm";
                        return null;
                    }
                    return Algorithm.ComputeHash(Data);
                }
            }
            catch (Exception E)
            {
                Error = "hash computation failed: " + E.Message;
                return null;
            }
        }

        private static HashAlgorithm CreateHash(HashAlgorithmName Hash)
        {
            if (Hash == HashAlgorithmName.SHA1) return SHA1.Create();
            if (Hash == HashAlgorithmName.SHA256) return SHA256.Create();
            if (Hash == HashAlgorithmName.SHA384) return SHA384.Create();
            if (Hash == HashAlgorithmName.SHA512) return SHA512.Create();
            return null;
        }

        // ------------------------------------------------------------ DER helpers

        private static bool ReadTlv(byte[] Data, ref int Offset, out int Tag, out int ContentOffset, out int ContentLength)
        {
            Tag = 0;
            ContentOffset = 0;
            ContentLength = 0;

            if ((Data == null) || (Offset < 0) || (Offset + 2 > Data.Length))
                return false;

            Tag = Data[Offset++];
            var LengthByte = Data[Offset++];
            if ((LengthByte & 0x80) == 0)
            {
                ContentLength = LengthByte;
            }
            else
            {
                var Count = LengthByte & 0x7F;
                if ((Count == 0) || (Count > 4) || (Offset + Count > Data.Length))
                    return false;

                ContentLength = 0;
                for (var I = 0; I < Count; I++)
                    ContentLength = (ContentLength << 8) | Data[Offset++];
            }

            if ((ContentLength < 0) || (Offset + ContentLength > Data.Length))
                return false;

            ContentOffset = Offset;
            Offset += ContentLength;
            return true;
        }

        private static byte[] Tlv(byte Tag, byte[] Content)
        {
            var Header = new List<byte> { Tag };
            Header.AddRange(DerLength(Content.Length));
            Header.AddRange(Content);
            return Header.ToArray();
        }

        private static byte[] DerLength(int Length)
        {
            if (Length < 0x80)
                return new[] { (byte)Length };

            var Bytes = new List<byte>();
            var Value = Length;
            while (Value > 0)
            {
                Bytes.Insert(0, (byte)Value);
                Value >>= 8;
            }

            Bytes.Insert(0, (byte)(0x80 | Bytes.Count));
            return Bytes.ToArray();
        }

        private static byte[] DerInteger(byte[] BigEndian)
        {
            var Value = TrimLeadingZeros(BigEndian);
            if ((Value.Length == 0) || ((Value[0] & 0x80) != 0))
            {
                var Padded = new byte[Value.Length + 1];
                Buffer.BlockCopy(Value, 0, Padded, 1, Value.Length);
                Value = Padded;
            }

            return Tlv(0x02, Value);
        }

        private static byte[] TrimUnsigned(byte[] Data, int Offset, int Length)
        {
            var Value = new byte[Length];
            Buffer.BlockCopy(Data, Offset, Value, 0, Length);
            return TrimLeadingZeros(Value);
        }

        private static byte[] TrimLeadingZeros(byte[] Value)
        {
            var Start = 0;
            while ((Start < Value.Length - 1) && (Value[Start] == 0))
                Start++;

            if (Start == 0)
                return Value;

            var Result = new byte[Value.Length - Start];
            Buffer.BlockCopy(Value, Start, Result, 0, Result.Length);
            return Result;
        }

        private static byte[] Concat(byte[] A, byte[] B)
        {
            var Result = new byte[A.Length + B.Length];
            Buffer.BlockCopy(A, 0, Result, 0, A.Length);
            Buffer.BlockCopy(B, 0, Result, A.Length, B.Length);
            return Result;
        }

        private static bool Match(byte[] Data, int DataOffset, byte[] Expected, int ExpectedOffset, int Length)
        {
            for (var I = 0; I < Length; I++)
            {
                if (Data[DataOffset + I] != Expected[ExpectedOffset + I])
                    return false;
            }
            return true;
        }

        // ------------------------------------------------------------ validation

        private static bool Validate(RSAParameters Parameters, out string Error)
        {
            Error = null;

            if ((Parameters.Modulus == null) || (Parameters.Modulus.Length < 64))
            {
                Error = "RSA modulus is missing or too short";
                return false;
            }
            if ((Parameters.Exponent == null) || (Parameters.Exponent.Length == 0))
            {
                Error = "RSA exponent is missing";
                return false;
            }
            if ((Parameters.Modulus[Parameters.Modulus.Length - 1] & 1) == 0)
            {
                Error = "RSA modulus must be odd";
                return false;
            }
            if ((Parameters.Exponent[Parameters.Exponent.Length - 1] & 1) == 0)
            {
                Error = "RSA exponent must be odd";
                return false;
            }

            return true;
        }

        private static void Validate(RSAParameters Parameters)
        {
            string Error;
            if (!Validate(Parameters, out Error))
                throw new ArgumentException(Error, nameof(Parameters));
        }

        private static int GetBitLength(byte[] BigEndian)
        {
            var Position = 0;
            while ((Position < BigEndian.Length) && (BigEndian[Position] == 0))
                Position++;

            if (Position >= BigEndian.Length)
                return 0;

            var Bits = (BigEndian.Length - Position - 1) * 8;
            var First = BigEndian[Position];
            while (First != 0)
            {
                Bits++;
                First >>= 1;
            }
            return Bits;
        }

        private static BigInteger FromBigEndian(byte[] Data)
        {
            if ((Data == null) || (Data.Length == 0))
                return BigInteger.Zero;

            var Little = new byte[Data.Length + 1];
            for (var I = 0; I < Data.Length; I++)
                Little[I] = Data[Data.Length - 1 - I];
            Little[Data.Length] = 0;
            return new BigInteger(Little);
        }

        private static byte[] ToBigEndian(BigInteger Value, int Length)
        {
            var Raw = Value.ToByteArray();
            if (Raw.Length > Length)
            {
                var Excess = Raw.Length - Length;
                for (var I = Length; I < Raw.Length; I++)
                    if (Raw[I] != 0)
                        return null;
                Array.Resize(ref Raw, Length);
            }

            var Result = new byte[Length];
            var Copy = Math.Min(Raw.Length, Length);
            for (var I = 0; I < Copy; I++)
                Result[Length - 1 - I] = Raw[I];
            return Result;
        }

        private static byte[] ToBeBytes(uint Value)
        {
            var Result = new List<byte>();
            while (Value > 0)
            {
                Result.Insert(0, (byte)Value);
                Value >>= 8;
            }

            if (Result.Count == 0)
                Result.Add(0);
            return Result.ToArray();
        }

        private static uint ToUInt32(byte[] BigEndian)
        {
            uint Result = 0;
            var Start = 0;
            while ((Start < BigEndian.Length - 1) && (BigEndian[Start] == 0))
                Start++;

            for (var I = Start; I < BigEndian.Length; I++)
                Result = (Result << 8) | BigEndian[I];
            return Result;
        }

        private static uint ReadLe32(byte[] Data, int Offset) =>
            (uint)(Data[Offset + 0] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));

        private static void WriteLe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset + 0] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }
    }
}

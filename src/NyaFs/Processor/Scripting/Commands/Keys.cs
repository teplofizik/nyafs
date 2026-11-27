using NyaFs.Keys;
using NyaFs.Processor;
using NyaFs.Processor.Scripting.Helper;
using System;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace NyaFs.Processor.Scripting.Commands
{
    /// <summary>Key profile management (list/use/import/remove).</summary>
    public class Keys : ScriptStepGenerator
    {
        public Keys() : base("keys")
        {
            AddConfig(new ScriptArgsConfig(0, new ScriptArgsParam[]
            {
                new Params.EnumScriptArgsParam("action", new[] { "list" })
            }));
            AddConfig(new ScriptArgsConfig(1, new ScriptArgsParam[]
            {
                new Params.EnumScriptArgsParam("action", new[] { "use", "remove" }),
                new Params.StringScriptArgsParam("profile")
            }));
            AddConfig(new ScriptArgsConfig(2, new ScriptArgsParam[]
            {
                new Params.EnumScriptArgsParam("action", new[] { "import" }),
                new Params.StringScriptArgsParam("profile"),
                new Params.LocalPathScriptArgsParam(),
                new Params.LocalPathScriptArgsParam()
            }));
            AddConfig(new ScriptArgsConfig(3, new ScriptArgsParam[]
            {
                new Params.EnumScriptArgsParam("action", new[] { "import-symmetric" }),
                new Params.StringScriptArgsParam("profile"),
                new Params.LocalPathScriptArgsParam()
            }));
            AddConfig(new ScriptArgsConfig(4, new ScriptArgsParam[]
            {
                new Params.EnumScriptArgsParam("action", new[] { "import-public" }),
                new Params.StringScriptArgsParam("profile"),
                new Params.LocalPathScriptArgsParam()
            }));
            AddConfig(new ScriptArgsConfig(5, new ScriptArgsParam[]
            {
                new Params.EnumScriptArgsParam("action", new[] { "import-public" }),
                new Params.StringScriptArgsParam("profile"),
                new Params.LocalPathScriptArgsParam(),
                new Params.StringScriptArgsParam("format")
            }));
            AddConfig(new ScriptArgsConfig(6, new ScriptArgsParam[]
            {
                new Params.EnumScriptArgsParam("action", new[] { "verify" }),
                new Params.StringScriptArgsParam("profile"),
                new Params.LocalPathScriptArgsParam(),
                new Params.LocalPathScriptArgsParam()
            }));
            AddConfig(new ScriptArgsConfig(7, new ScriptArgsParam[]
            {
                new Params.EnumScriptArgsParam("action", new[] { "verify" }),
                new Params.StringScriptArgsParam("profile"),
                new Params.LocalPathScriptArgsParam(),
                new Params.LocalPathScriptArgsParam(),
                new Params.StringScriptArgsParam("hash"),
                new Params.StringScriptArgsParam("padding")
            }));
            AddConfig(new ScriptArgsConfig(8, new ScriptArgsParam[]
            {
                new Params.EnumScriptArgsParam("action", new[] { "import" }),
                new Params.StringScriptArgsParam("profile"),
                new Params.LocalPathScriptArgsParam()
            }));
        }

        public override ScriptStep Get(ScriptArgs Args)
        {
            var A = Args.RawArgs;
            switch (Args.ArgConfig)
            {
                case 0: return new KeysStep("list", null, null, null);
                case 1: return new KeysStep(A[0], A[1], null, null);
                case 2: return new KeysStep(A[0], A[1], A[2], A[3]);
                case 3: return new KeysStep(A[0], A[1], A[2], null);
                case 4: return new KeysStep("import-public", A[1], A[2], null);
                case 5: return new KeysStep("import-public", A[1], A[2], null, Format: A[3]);
                case 6: return new KeysStep("verify", A[1], A[2], A[3]);
                case 7: return new KeysStep("verify", A[1], A[2], A[3], Hash: A[4], Padding: A[5]);
                default: return new KeysStep("import", A[1], A[2], null);
            }
        }

        public class KeysStep : ScriptStep
        {
            private readonly string Action;
            private readonly string Profile;
            private readonly string PrivateFile;
            private readonly string CertificateFile;
            private readonly string Format;
            private readonly string Hash;
            private readonly string Padding;

            public KeysStep(string Action, string Profile, string PrivateFile, string CertificateFile,
                string Format = null, string Hash = null, string Padding = null) : base("keys")
            {
                this.Action = Action.ToLowerInvariant();
                this.Profile = Profile;
                this.PrivateFile = PrivateFile;
                this.CertificateFile = CertificateFile;
                this.Format = Format;
                this.Hash = Hash;
                this.Padding = Padding;
            }

            private static bool TryReadPublicMaterial(byte[] Private, string CertificatePath,
                out RSAParameters Parameters, out byte[] CertificateRaw, out string Algorithm, out string Error)
            {
                Parameters = new RSAParameters();
                CertificateRaw = null;
                Algorithm = "";
                Error = null;

                if (CertificatePath != null)
                {
                    try
                    {
                        var Certificate = new X509Certificate2(File.ReadAllBytes(CertificatePath));
                        if (!RsaPublicKey.TryParse(Certificate.RawData, "der", out Parameters, out Error))
                        {
                            Error = "Cannot read certificate public key: " + Error;
                            return false;
                        }

                        CertificateRaw = Certificate.RawData;
                        Algorithm = Certificate.PublicKey.Oid.FriendlyName ?? "";
                        return true;
                    }
                    catch (Exception E)
                    {
                        Error = "Cannot read certificate: " + E.Message;
                        return false;
                    }
                }

#if NETSTANDARD2_0
                Error = "Importing a private key without a certificate requires net8.0 or newer";
                return false;
#else
                try
                {
                    using (var Rsa = NyaFs.ImageFormat.Composite.FitSignature.LoadPrivateKey(Private))
                    {
                        Parameters = Rsa.ExportParameters(false);
                        Algorithm = "RSA-" + Rsa.KeySize;
                    }
                    return true;
                }
                catch (Exception E)
                {
                    Error = "Cannot read private key: " + E.Message;
                    return false;
                }
#endif
            }

            public override ScriptStepResult Exec(ImageProcessor Processor)
            {
                try
                {
                    switch (Action)
                    {
                        case "list":
                            foreach (var Key in Processor.KeyStore.List())
                                Log.Write(0, Key.ToString());
                            return new ScriptStepResult(ScriptStepStatus.Ok, null);

                        case "use":
                            if (Processor.KeyStore.Find(Profile) == null)
                                return new ScriptStepResult(ScriptStepStatus.Error, "Key profile not found: " + Profile);
                            Processor.KeyStore.ActiveProfile = Profile;
                            return new ScriptStepResult(ScriptStepStatus.Ok, "Active key: " + Profile);

                        case "remove":
                            string RemoveError;
                            if (!Processor.KeyStore.Remove(Profile, out RemoveError))
                                return new ScriptStepResult(ScriptStepStatus.Error, RemoveError);
                            return new ScriptStepResult(ScriptStepStatus.Ok, "Removed key profile: " + Profile);

                        case "import":
                            {
                                var PrivatePath = this.DetectFilePath(PrivateFile);
                                if (PrivatePath == null)
                                    return new ScriptStepResult(ScriptStepStatus.Error, "Private key not found");

                                var CertificatePath = (CertificateFile == null) ? null : this.DetectFilePath(CertificateFile);
                                var Private = File.ReadAllBytes(PrivatePath);

                                RSAParameters Parameters;
                                byte[] CertificateRaw;
                                string Algorithm;
                                string KeyError;
                                if (!TryReadPublicMaterial(Private, CertificatePath, out Parameters,
                                    out CertificateRaw, out Algorithm, out KeyError))
                                    return new ScriptStepResult(ScriptStepStatus.Error, KeyError);

                                var Record = new KeyRecord
                                {
                                    Id = Profile,
                                    Name = Profile,
                                    Kind = KeyKind.Asymmetric,
                                    Usage = KeyUsage.SignVerify,
                                    Algorithm = Algorithm,
                                    Fingerprint = RsaPublicKey.Fingerprint(Parameters),
                                    Hash = "SHA256",
                                    Padding = "",
                                    Certificate = CertificateRaw,
                                    PublicKey = RsaPublicKey.EncodeSubjectPublicKeyInfo(Parameters),
                                    ProtectedPrivate = FileKeyStore.Protect(Private)
                                };

                                string Error;
                                if (!Processor.KeyStore.Save(Record, out Error))
                                    return new ScriptStepResult(ScriptStepStatus.Error, Error);
                                return new ScriptStepResult(ScriptStepStatus.Ok, "Imported key profile: " + Profile);
                            }

                        case "import-symmetric":
                            {
                                var SecretPath = this.DetectFilePath(PrivateFile);
                                if (SecretPath == null)
                                    return new ScriptStepResult(ScriptStepStatus.Error, "Secret file not found");

                                var Secret = File.ReadAllBytes(SecretPath);
                                var Record = new KeyRecord
                                {
                                    Id = Profile,
                                    Name = Profile,
                                    Kind = KeyKind.Symmetric,
                                    Usage = KeyUsage.EncryptDecrypt,
                                    Algorithm = "AES",
                                    Fingerprint = FileKeyStore.Fingerprint(Secret),
                                    ProtectedSecret = FileKeyStore.Protect(Secret)
                                };

                                string Error;
                                if (!Processor.KeyStore.Save(Record, out Error))
                                    return new ScriptStepResult(ScriptStepStatus.Error, Error);
                                return new ScriptStepResult(ScriptStepStatus.Ok, "Imported symmetric key profile: " + Profile);
                            }

                        case "import-public":
                            {
                                var KeyPath = this.DetectFilePath(PrivateFile);
                                if (KeyPath == null)
                                    return new ScriptStepResult(ScriptStepStatus.Error, "Public key file not found");

                                RSAParameters Parameters;
                                string KeyError;
                                var Material = File.ReadAllBytes(KeyPath);
                                if (!RsaPublicKey.TryParse(Material, Format, out Parameters, out KeyError))
                                    return new ScriptStepResult(ScriptStepStatus.Error,
                                        "Cannot parse public key: " + KeyError);

                                var Record = new KeyRecord
                                {
                                    Id = Profile,
                                    Name = Profile,
                                    Kind = KeyKind.Asymmetric,
                                    Usage = KeyUsage.Verify,
                                    Algorithm = "RSA-" + (Parameters.Modulus.Length * 8),
                                    Fingerprint = RsaPublicKey.Fingerprint(Parameters),
                                    Hash = "SHA256",
                                    Padding = "",
                                    PublicKey = RsaPublicKey.EncodeSubjectPublicKeyInfo(Parameters)
                                };

                                string Error;
                                if (!Processor.KeyStore.Save(Record, out Error))
                                    return new ScriptStepResult(ScriptStepStatus.Error, Error);
                                return new ScriptStepResult(ScriptStepStatus.Ok, "Imported public key profile: " + Profile);
                            }

                        case "verify":
                            {
                                var Record = Processor.KeyStore.Find(Profile);
                                if (Record == null)
                                    return new ScriptStepResult(ScriptStepStatus.Error, "Key profile not found: " + Profile);

                                var DataPath = this.DetectFilePath(PrivateFile);
                                var SignaturePath = this.DetectFilePath(CertificateFile);
                                if ((DataPath == null) || (SignaturePath == null))
                                    return new ScriptStepResult(ScriptStepStatus.Error, "Data or signature file not found");

                                string Error;
                                var Data = File.ReadAllBytes(DataPath);
                                var Signature = File.ReadAllBytes(SignaturePath);
                                if (!RsaPublicKey.Verify(Record, Data, Signature, Hash, Padding, out Error))
                                    return new ScriptStepResult(ScriptStepStatus.Error,
                                        "Signature verification failed: " + Error);

                                return new ScriptStepResult(ScriptStepStatus.Ok, "Signature valid: " + Profile);
                            }

                        default:
                            return new ScriptStepResult(ScriptStepStatus.Error, "Unknown keys action: " + Action);
                    }
                }
                catch (Exception E)
                {
                    return new ScriptStepResult(ScriptStepStatus.Error, "keys failed: " + E.Message);
                }
            }
        }
    }
}

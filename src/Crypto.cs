// Logical compatibility port of @turnkey/crypto@2.8.8
//
// Upstream snapshot:
//   tests/UpstreamSources/turnkey-crypto-2.8.8/
//
// Files covered:
//   ts-source/constants.ts            -> Crypto.Constants nested class
//   ts-source/math.ts                 -> Crypto.Math nested class (ModSqrt)
//   ts-source/crypto.ts (subset)      -> GetPublicKey / GenerateP256KeyPair /
//                                        HpkeEncrypt / HpkeDecrypt /
//                                        BuildAdditionalAssociatedData /
//                                        CompressRawPublicKey /
//                                        UncompressRawPublicKey /
//                                        FormatHpkeBuf, plus the internal
//                                        helpers BuildLabeledIkm /
//                                        BuildLabeledInfo / ExtractAndExpand
//   ts-source/crypto.ts HKDF helpers  -> Crypto.Hkdf nested class
//                                        (port of @noble/hashes/hkdf)
//   ts-source/turnkey.ts (subset)     -> Curve enum / DecryptCredentialBundle /
//                                        EncryptPrivateKeyToBundle /
//                                        DecryptExportBundle /
//                                        VerifySessionJwtSignature
//
// Email OTP subset, ported from @turnkey/crypto@2.15.0
// (supplementary pin, see docs/adr/0006-supplementary-feature-pins.md):
//
// Upstream snapshot:
//   tests/UpstreamSources/turnkey-crypto-2.15.0/
//
// Files covered:
//   ts-source/constants.ts (subset)   -> Constants.PRODUCTION_TLS_FETCHER_SIGN_PUBLIC_KEY
//   ts-source/turnkey.ts (subset)     -> EncryptOtpCodeToBundle /
//                                        VerifyOtpVerificationToken /
//                                        VerificationTokenClaims
//   The HPKE path these call (hpkeEncrypt without purposeBinding,
//   formatHpkeBuf, verifyEnclaveSignature) is unchanged in wire format from
//   2.8.8; the 2.8.8 implementations above are reused.
//
// Deliberately outside the supported surface:
//   hpkeAuthEncrypt, quorumKeyEncrypt, extractPrivateKeyFromPKCS8Bytes,
//   fromDerSignature, toDerSignature
//   verifyStampSignature, encryptWalletToBundle, encryptToEnclave,
//   encryptOauth2ClientSecret, encryptOnRampSecret
//   proof.ts (AWS Nitro attestation chain)
//
// Adaptations:
//   - System.Text.Json source generation (TurnkeyJsonContext) replaces
//     reflection-based serializers. Signed DTO paths use explicit generated
//     metadata and deterministic property order.
//   - BouncyCastle 2.5.0 wraps ECDSA / ECDH / AES-GCM / SHA-256 / HMAC /
//     BigInteger / EC point / Ed25519 primitives only. HPKE, HKDF,
//     Tonelli-Shanks, and bundle parsing logic remain explicit adaptations of
//     the pinned upstream TypeScript.
//   - Newtonsoft.Json dependency dropped.

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Security.Cryptography;
using System.Text.Json;
using Org.BouncyCastle.Asn1;
using Org.BouncyCastle.Asn1.X9;
using Org.BouncyCastle.Crypto.Agreement;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Security;

namespace Turnkey
{
    /// <summary>
    /// Cryptographic primitives and Turnkey bundle helpers. Logical
    /// compatibility port of <c>@turnkey/crypto</c> version 2.8.8, plus the
    /// email OTP helpers of version 2.15.0.
    /// </summary>
    public static class Crypto
    {
        #region Constants

        /// <summary>
        /// Constants from upstream <c>constants.ts</c> used by this port.
        /// Bytes match the upstream <c>Uint8Array(...)</c> literals verbatim.
        /// </summary>
        public static class Constants
        {
            // HPKE constants are exposed as ReadOnlyMemory<byte> over private
            // backing arrays. A `public static readonly byte[]` protects only the
            // reference: any caller could write `Constants.AES_KEY_INFO[0] = 0`
            // and silently repoint every subsequent HPKE key derivation in the
            // process. The internal *_BYTES backing keeps byte[] semantics for
            // in-assembly use; the public surface is read-only.

            // HPKE KEM/HPKE suite IDs.
            internal static readonly byte[] SUITE_ID_1_BYTES = { 75, 69, 77, 0, 16 }; // "KEM\0\x10"
            internal static readonly byte[] SUITE_ID_2_BYTES = { 72, 80, 75, 69, 0, 16, 0, 1, 0, 2 }; // "HPKE\0\x10\0\x01\0\x02"
            internal static readonly byte[] HPKE_VERSION_BYTES = { 72, 80, 75, 69, 45, 118, 49 }; // "HPKE-v1"

            // HPKE labels.
            internal static readonly byte[] LABEL_SECRET_BYTES = { 115, 101, 99, 114, 101, 116 }; // "secret"
            internal static readonly byte[] LABEL_EAE_PRK_BYTES = { 101, 97, 101, 95, 112, 114, 107 }; // "eae_prk"
            internal static readonly byte[] LABEL_SHARED_SECRET_BYTES =
            {
                115, 104, 97, 114, 101, 100, 95, 115, 101, 99, 114, 101, 116, // "shared_secret"
            };

            internal static readonly byte[] AES_KEY_INFO_BYTES =
            {
                0, 32, 72, 80, 75, 69, 45, 118, 49, 72, 80, 75, 69, 0, 16, 0, 1, 0, 2, 107,
                101, 121, 0, 143, 195, 174, 184, 50, 73, 10, 75, 90, 179, 228, 32, 35, 40,
                125, 178, 154, 31, 75, 199, 194, 34, 192, 223, 34, 135, 39, 183, 10, 64, 33,
                18, 47, 63, 4, 233, 32, 108, 209, 36, 19, 80, 53, 41, 180, 122, 198, 166, 48,
                185, 46, 196, 207, 125, 35, 69, 8, 208, 175, 151, 113, 201, 158, 80,
            };

            internal static readonly byte[] IV_INFO_BYTES =
            {
                0, 12, 72, 80, 75, 69, 45, 118, 49, 72, 80, 75, 69, 0, 16, 0, 1, 0, 2, 98, 97,
                115, 101, 95, 110, 111, 110, 99, 101, 0, 143, 195, 174, 184, 50, 73, 10, 75,
                90, 179, 228, 32, 35, 40, 125, 178, 154, 31, 75, 199, 194, 34, 192, 223, 34,
                135, 39, 183, 10, 64, 33, 18, 47, 63, 4, 233, 32, 108, 209, 36, 19, 80, 53,
                41, 180, 122, 198, 166, 48, 185, 46, 196, 207, 125, 35, 69, 8, 208, 175, 151,
                113, 201, 158, 80,
            };

            // Each getter returns an INDEPENDENT copy of its backing array.
            // Returning `ReadOnlyMemory<byte>` over the backing directly is not
            // enough: `ReadOnlyMemory<byte>` is read-only only at the API level,
            // and `MemoryMarshal.TryGetArray` recovers the wrapped array, letting
            // a caller mutate the process-wide backing store. A fresh copy per
            // access closes that escape hatch; internal derivation reads the
            // *_BYTES backing directly and never pays this allocation.

            /// <summary>HPKE KEM suite ID, <c>"KEM\0\x10"</c>.</summary>
            public static ReadOnlyMemory<byte> SUITE_ID_1 => (byte[])SUITE_ID_1_BYTES.Clone();

            /// <summary>HPKE suite ID, <c>"HPKE\0\x10\0\x01\0\x02"</c>.</summary>
            public static ReadOnlyMemory<byte> SUITE_ID_2 => (byte[])SUITE_ID_2_BYTES.Clone();

            /// <summary>HPKE version label, <c>"HPKE-v1"</c>.</summary>
            public static ReadOnlyMemory<byte> HPKE_VERSION => (byte[])HPKE_VERSION_BYTES.Clone();

            /// <summary>HPKE <c>"secret"</c> label.</summary>
            public static ReadOnlyMemory<byte> LABEL_SECRET => (byte[])LABEL_SECRET_BYTES.Clone();

            /// <summary>HPKE <c>"eae_prk"</c> label.</summary>
            public static ReadOnlyMemory<byte> LABEL_EAE_PRK => (byte[])LABEL_EAE_PRK_BYTES.Clone();

            /// <summary>HPKE <c>"shared_secret"</c> label.</summary>
            public static ReadOnlyMemory<byte> LABEL_SHARED_SECRET => (byte[])LABEL_SHARED_SECRET_BYTES.Clone();

            /// <summary>Pre-computed HKDF expand "info" for the 32-byte AES key.</summary>
            public static ReadOnlyMemory<byte> AES_KEY_INFO => (byte[])AES_KEY_INFO_BYTES.Clone();

            /// <summary>Pre-computed HKDF expand "info" for the 12-byte AES-GCM IV.</summary>
            public static ReadOnlyMemory<byte> IV_INFO => (byte[])IV_INFO_BYTES.Clone();

            /// <summary>SEC1 uncompressed P-256 public key length, bytes (0x04 + X + Y).</summary>
            public const int UNCOMPRESSED_PUB_KEY_LENGTH_BYTES = 65;

            /// <summary>Production signer used by Turnkey to sign export/import bundles.</summary>
            /// <remarks>
            /// Declared <c>static readonly</c>, not <c>const</c>: a C# <c>const</c>
            /// is inlined into every consuming assembly at that assembly's compile
            /// time, so a rotated key would not reach a consumer that merely
            /// upgrades the package. <c>static readonly</c> is read from this
            /// assembly at run time, so a package upgrade is sufficient.
            /// </remarks>
            public static readonly string PRODUCTION_SIGNER_SIGN_PUBLIC_KEY =
                "04cf288fe433cc4e1aa0ce1632feac4ea26bf2f5a09dcfe5a42c398e06898710330f0572882f4dbdf0f5304b8fc8703acd69adca9a4bbf7f5d00d20a5e364b2569";

            /// <summary>Production notarizer used by Turnkey to sign session JWTs.</summary>
            /// <remarks>See the rotation note on
            /// <see cref="PRODUCTION_SIGNER_SIGN_PUBLIC_KEY"/>.</remarks>
            public static readonly string PRODUCTION_NOTARIZER_SIGN_PUBLIC_KEY =
                "04d498aa87ac3bf982ac2b5dd9604d0074905cfbda5d62727c5a237b895e6749205e9f7cd566909c4387f6ca25c308445c60884b788560b785f4a96ac33702a469";

            /// <summary>
            /// Production TLS fetcher signing key. Turnkey signs email OTP
            /// encryption target bundles and OTP verification tokens with it.
            /// Ported from <c>@turnkey/crypto@2.15.0</c> <c>constants.ts</c>.
            /// </summary>
            /// <remarks>
            /// This is a different key from
            /// <see cref="PRODUCTION_SIGNER_SIGN_PUBLIC_KEY"/>. The OTP helpers
            /// verify against exactly this key; the signer rotation set in
            /// <see cref="ROTATION_SIGNER_SIGN_PUBLIC_KEYS"/> never applies to
            /// it. See the rotation note on
            /// <see cref="PRODUCTION_SIGNER_SIGN_PUBLIC_KEY"/> for why this is
            /// <c>static readonly</c>.
            /// </remarks>
            public static readonly string PRODUCTION_TLS_FETCHER_SIGN_PUBLIC_KEY =
                "046b4f88421f76b6ba418afc2ea1d8ced671337d7db6b80478a60d8531bf8f17fa9a512f0fef96fc0c9b4cd9dff70b34992e520ce04c79d931f6ff6296b547d201";

            /// <summary>
            /// Signer keys accepted alongside — never instead of —
            /// <see cref="PRODUCTION_SIGNER_SIGN_PUBLIC_KEY"/> during a signer
            /// rotation overlap window. Empty outside a rotation.
            /// </summary>
            /// <remarks>
            /// Deliberately additive. Rotating by *replacing* the pinned key leaves
            /// a window in which bundles signed by the other key are rejected, and
            /// makes "swap the pin" the normal maintenance operation — exactly what
            /// an attacker wants to induce. Accepting the union means old and new
            /// anchors both verify during the overlap; the retired key is removed in
            /// a later, separate change.
            /// </remarks>
            public static readonly IReadOnlyList<string> ROTATION_SIGNER_SIGN_PUBLIC_KEYS =
                new ReadOnlyCollection<string>(new string[0]);
        }

        #endregion

        #region Diagnostics

        /// <summary>
        /// Optional diagnostic sink for conditions upstream reports through
        /// <c>console.warn</c>.
        /// </summary>
        /// <remarks>
        /// The upstream TypeScript writes these warnings to the JavaScript
        /// console. A .NET library has no equivalent ambient console to write
        /// to, so this port drops them by default and lets the host opt in to
        /// receiving them.
        /// </remarks>
        public static class Diagnostics
        {
            /// <summary>
            /// Invoked with a human-readable message wherever upstream calls
            /// <c>console.warn</c>. Defaults to <c>null</c> (warnings
            /// discarded). Exceptions thrown by the handler propagate to the
            /// caller of the SDK operation that raised the warning.
            /// </summary>
            /// <example>
            /// <code>
            /// Crypto.Diagnostics.OnWarning = msg => logger.LogWarning(msg);
            /// </code>
            /// </example>
            public static Action<string>? OnWarning { get; set; }

            internal static void Warn(string message)
            {
                OnWarning?.Invoke(message);
            }
        }

        #endregion

        #region Curve enum (turnkey.ts type)

        /// <summary>
        /// EC curve identifier. Mirrors the upstream union type
        /// <c>"CURVE_P256" | "CURVE_SECP256K1"</c> exposed by
        /// <see cref="UncompressRawPublicKey(byte[], Curve)"/>.
        /// </summary>
        public enum Curve
        {
            P256,
            Secp256k1,
        }

        #endregion

        #region Math (math.ts)

        /// <summary>
        /// Mathematical helpers ported from upstream <c>math.ts</c>.
        /// </summary>
        public static class Math
        {
            /// <summary>
            /// Modular square root via Tonelli-Shanks. Equivalent to
            /// upstream <c>math.ts modSqrt</c>.
            /// </summary>
            /// <param name="x">Value to take the square root of.</param>
            /// <param name="p">Prime modulus.</param>
            /// <returns>One square root of <paramref name="x"/> modulo <paramref name="p"/>.</returns>
            /// <remarks>
            /// JS <c>BigInt %</c> keeps the sign of the dividend, so upstream
            /// <c>x % p</c> on a negative <paramref name="x"/> stays negative
            /// and then fails the <c>squareRoot * squareRoot % p !== base</c>
            /// check (since the right-hand side is negative). This port
            /// reproduces the same outcome explicitly by throwing the same
            /// upstream error for negative input.
            /// </remarks>
            public static BigInteger ModSqrt(BigInteger x, BigInteger p)
            {
                if (p.CompareTo(BigInteger.Zero) <= 0)
                {
                    throw new ArgumentException("p must be positive");
                }
                // Upstream JS computes base = x % p and then verifies
                // squareRoot * squareRoot % p == base. For negative x the
                // JS remainder is negative, which mismatches the always-
                // positive RHS and triggers
                // "could not find a modular square root". Match that.
                if (x.SignValue < 0)
                {
                    throw new InvalidOperationException("could not find a modular square root");
                }
                var baseVal = x.Mod(p);

                // p % 4 == 3 fast path (applies to NIST P-256 / P-384 / P-521).
                if (p.TestBit(0) && p.TestBit(1))
                {
                    var q = p.Add(BigInteger.One).ShiftRight(2);
                    var squareRoot = baseVal.ModPow(q, p);

                    if (!squareRoot.Multiply(squareRoot).Mod(p).Equals(baseVal))
                    {
                        throw new InvalidOperationException("could not find a modular square root");
                    }
                    return squareRoot;
                }
                throw new InvalidOperationException("unsupported modulus value");
            }
        }

        #endregion

        #region HKDF (port of @noble/hashes/hkdf)

        /// <summary>
        /// RFC 5869 HKDF-HMAC-SHA256. Equivalent to <c>@noble/hashes/hkdf</c>
        /// which upstream <c>crypto.ts</c> imports.
        /// </summary>
        public static class Hkdf
        {
            private const int HashLen = 32; // SHA-256 output length, bytes.

            /// <summary>
            /// HKDF Extract. RFC 5869 §2.2.
            /// </summary>
            public static byte[] Extract(byte[] salt, byte[] ikm)
            {
                if (salt == null || salt.Length == 0)
                {
                    salt = new byte[HashLen]; // RFC 5869: salt defaults to HashLen zero bytes.
                }
                using (var hmac = new HMACSHA256(salt))
                {
                    return hmac.ComputeHash(ikm ?? Array.Empty<byte>());
                }
            }

            /// <summary>
            /// HKDF Expand. RFC 5869 §2.3.
            /// </summary>
            public static byte[] Expand(byte[] prk, byte[] info, int length)
            {
                if (prk == null || prk.Length < HashLen)
                {
                    throw new ArgumentException("PRK must be at least HashLen bytes");
                }
                if (length > 255 * HashLen)
                {
                    throw new ArgumentException(
                        "Output length cannot exceed 255 * HashLen (" + (255 * HashLen) + " bytes)");
                }
                if (info == null)
                {
                    info = Array.Empty<byte>();
                }

                int n = (length + HashLen - 1) / HashLen; // ceil(length / HashLen)
                var okm = new byte[n * HashLen];
                var tPrev = Array.Empty<byte>();

                using (var hmac = new HMACSHA256(prk))
                {
                    for (int i = 1; i <= n; i++)
                    {
                        var input = new byte[tPrev.Length + info.Length + 1];
                        Array.Copy(tPrev, 0, input, 0, tPrev.Length);
                        Array.Copy(info, 0, input, tPrev.Length, info.Length);
                        input[input.Length - 1] = (byte)i;

                        var t = hmac.ComputeHash(input);
                        Array.Copy(t, 0, okm, (i - 1) * HashLen, HashLen);
                        tPrev = t;
                    }
                }

                var result = new byte[length];
                Array.Copy(okm, 0, result, 0, length);
                // okm is a full HashLen-aligned expansion of the PRK; the
                // bytes past `length` are unreturned key material.
                CryptographicOperations.ZeroMemory(okm);
                return result;
            }
        }

        #endregion

        #region Nested DTOs

        /// <summary>HPKE decrypt parameters; equivalent to upstream object literal.</summary>
        public class HpkeDecryptParams
        {
            public byte[]? CiphertextBuf { get; set; }
            public byte[]? EncappedKeyBuf { get; set; }
            public string? ReceiverPriv { get; set; }
        }

        /// <summary>HPKE encrypt parameters; equivalent to upstream object literal.</summary>
        public class HpkeEncryptParams
        {
            public byte[]? PlainTextBuf { get; set; }
            public byte[]? TargetKeyBuf { get; set; }
        }

        /// <summary>P-256 key pair (hex-encoded) returned by <see cref="GenerateP256KeyPair"/>.</summary>
        public class KeyPair
        {
            public string PrivateKey { get; set; } = string.Empty;
            public string PublicKey { get; set; } = string.Empty;
            public string PublicKeyUncompressed { get; set; } = string.Empty;
        }

        /// <summary>
        /// Parameters for <see cref="EncryptPrivateKeyToBundle"/>. Mirrors the
        /// upstream <c>encryptPrivateKeyToBundle</c> options object.
        /// </summary>
        public class EncryptPrivateKeyToBundleParams
        {
            public string? PrivateKey { get; set; }
            public string? ImportBundle { get; set; }
            public string? OrganizationId { get; set; }
            public string? UserId { get; set; }
            public string? KeyFormat { get; set; }

            /// <summary>
            /// Override the production signer key for testing only. Equivalent
            /// to upstream <c>dangerouslyOverrideSignerPublicKey</c>.
            /// </summary>
            /// <remarks>
            /// Setting this replaces the pinned production trust anchor, so a
            /// value reaching it from deserialized/user-controlled input
            /// disables enclave signature verification entirely. It is marked
            /// <see cref="System.Text.Json.Serialization.JsonIgnoreAttribute"/>
            /// so no JSON payload can ever bind it, hidden from IntelliSense,
            /// and obsoleted so every deliberate use is visible in build output.
            /// </remarks>
            [System.Text.Json.Serialization.JsonIgnore]
            [EditorBrowsable(EditorBrowsableState.Never)]
            [Obsolete(
                "Test-only trust-anchor override. Setting this disables enclave signature "
                + "verification against the pinned production signer key. Never set it from "
                + "configuration, deserialized JSON, or any other untrusted input.",
                error: false)]
            public string? DangerouslyOverrideSignerPublicKey { get; set; }
        }

        /// <summary>
        /// Parameters for <see cref="DecryptExportBundle"/>. Mirrors the
        /// upstream <c>decryptExportBundle</c> options object.
        /// </summary>
        public class DecryptExportBundleParams
        {
            public string? ExportBundle { get; set; }
            public string? EmbeddedKey { get; set; }
            public string? OrganizationId { get; set; }
            public bool ReturnMnemonic { get; set; }
            public string? KeyFormat { get; set; }

            /// <summary>
            /// Override the production signer key for testing only. Equivalent
            /// to upstream <c>dangerouslyOverrideSignerPublicKey</c>.
            /// </summary>
            /// <remarks>
            /// Setting this replaces the pinned production trust anchor, so a
            /// value reaching it from deserialized/user-controlled input
            /// disables enclave signature verification entirely. It is marked
            /// <see cref="System.Text.Json.Serialization.JsonIgnoreAttribute"/>
            /// so no JSON payload can ever bind it, hidden from IntelliSense,
            /// and obsoleted so every deliberate use is visible in build output.
            /// </remarks>
            [System.Text.Json.Serialization.JsonIgnore]
            [EditorBrowsable(EditorBrowsableState.Never)]
            [Obsolete(
                "Test-only trust-anchor override. Setting this disables enclave signature "
                + "verification against the pinned production signer key. Never set it from "
                + "configuration, deserialized JSON, or any other untrusted input.",
                error: false)]
            public string? DangerouslyOverrideSignerPublicKey { get; set; }
        }

        /// <summary>
        /// JSON shape returned by <see cref="FormatHpkeBuf"/>. The two fields
        /// match the upstream <c>JSON.stringify({ encappedPublic, ciphertext })</c>
        /// output.
        /// </summary>
        public class HpkeBundlePayload
        {
            [System.Text.Json.Serialization.JsonPropertyName("encappedPublic")]
            public string EncappedPublic { get; set; } = string.Empty;

            [System.Text.Json.Serialization.JsonPropertyName("ciphertext")]
            public string Ciphertext { get; set; } = string.Empty;
        }

        #endregion

        #region crypto.ts public surface

        /// <summary>
        /// Derive the SEC1 public key bytes from a private key.
        /// Equivalent to upstream <c>crypto.ts getPublicKey</c>.
        /// </summary>
        public static byte[] GetPublicKey(byte[] privateKey, bool isCompressed = true)
        {
            // Upstream uses noble's p256.getPublicKey which validates that
            // the private key is exactly 32 bytes and that the scalar lies
            // in [1, n-1]. Mirror that here.
            var (d, domainParams) = ValidateAndDeserializeP256PrivateKey(privateKey);
            var publicKeyParams = new ECPublicKeyParameters(
                domainParams.G.Multiply(d), domainParams);
            return publicKeyParams.Q.GetEncoded(isCompressed);
        }

        /// <summary>
        /// Hex-string overload of <see cref="GetPublicKey(byte[], bool)"/>.
        /// </summary>
        public static byte[] GetPublicKey(string privateKeyHex, bool isCompressed = true)
        {
            return GetPublicKey(Encoding.Uint8ArrayFromHexString(privateKeyHex), isCompressed);
        }

        /// <summary>
        /// Generate a random P-256 key pair. Equivalent to upstream
        /// <c>crypto.ts generateP256KeyPair</c>. The private key is sampled as
        /// 32 random bytes (then validated by <c>GetPublicKey</c>); identical
        /// to the upstream <c>randomBytes(32)</c> + <c>getPublicKey</c> flow.
        /// </summary>
        public static KeyPair GenerateP256KeyPair()
        {
            // Match upstream: privateKey = randomBytes(32). The valid scalar
            // range check is left to GetPublicKey() / EC math (same as upstream).
            var random = new SecureRandom();
            var privateKey = new byte[32];
            random.NextBytes(privateKey);

            var publicKeyCompressed = GetPublicKey(privateKey, isCompressed: true);
            var publicKeyUncompressed = GetPublicKey(privateKey, isCompressed: false);

            return new KeyPair
            {
                PrivateKey = Encoding.Uint8ArrayToHexString(privateKey),
                PublicKey = Encoding.Uint8ArrayToHexString(publicKeyCompressed),
                PublicKeyUncompressed = Encoding.Uint8ArrayToHexString(publicKeyUncompressed),
            };
        }

        /// <summary>
        /// HPKE-Base mode decrypt (P-256 / HKDF-SHA256 / AES-128-GCM).
        /// Equivalent to upstream <c>crypto.ts hpkeDecrypt</c>.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// Wraps any underlying decryption failure with the upstream
        /// message <c>"Unable to perform hpkeDecrypt: ..."</c>.
        /// </exception>
        public static byte[] HpkeDecrypt(HpkeDecryptParams parameters)
        {
            // Argument validation runs outside the try: a missing required
            // parameter is a caller bug, not a decryption failure, and must not
            // be relabelled as one.
            if (parameters == null) throw new ArgumentNullException(nameof(parameters));
            var ciphertextBuf = parameters.CiphertextBuf
                                ?? throw new ArgumentNullException(nameof(parameters.CiphertextBuf));
            var encappedKeyBuf = parameters.EncappedKeyBuf
                                 ?? throw new ArgumentNullException(nameof(parameters.EncappedKeyBuf));
            var receiverPriv = parameters.ReceiverPriv
                               ?? throw new ArgumentNullException(nameof(parameters.ReceiverPriv));

            try
            {
                var receiverPrivBytes = Encoding.Uint8ArrayFromHexString(receiverPriv);
                var receiverPubBuf = GetPublicKey(receiverPrivBytes, false);

                var aad = BuildAdditionalAssociatedData(encappedKeyBuf, receiverPubBuf);
                var ss = DeriveSS(encappedKeyBuf, receiverPriv);
                var kemContext = GetKemContext(encappedKeyBuf, Encoding.Uint8ArrayToHexString(receiverPubBuf));

                var ikm = BuildLabeledIkm(Constants.LABEL_EAE_PRK_BYTES, ss, Constants.SUITE_ID_1_BYTES);
                var info = BuildLabeledInfo(Constants.LABEL_SHARED_SECRET_BYTES, kemContext, Constants.SUITE_ID_1_BYTES, 32);
                var sharedSecret = ExtractAndExpand(Array.Empty<byte>(), ikm, info, 32);

                ikm = BuildLabeledIkm(Constants.LABEL_SECRET_BYTES, Array.Empty<byte>(), Constants.SUITE_ID_2_BYTES);
                info = Constants.AES_KEY_INFO_BYTES;
                var key = ExtractAndExpand(sharedSecret, ikm, info, 32);

                info = Constants.IV_INFO_BYTES;
                var iv = ExtractAndExpand(sharedSecret, ikm, info, 12);

                return AesGcmDecrypt(ciphertextBuf, key, iv, aad);
            }
            catch (Exception error) when (!IsPassThrough(error))
            {
                throw new InvalidOperationException(
                    "Unable to perform hpkeDecrypt: " + error.Message + " ", error);
            }
        }

        /// <summary>
        /// HPKE-Base mode encrypt (P-256 / HKDF-SHA256 / AES-128-GCM).
        /// Equivalent to upstream <c>crypto.ts hpkeEncrypt</c>.
        /// </summary>
        /// <returns>
        /// The byte concatenation
        /// <c>compressed(senderPub) || ciphertext</c>, ready to feed to
        /// <see cref="FormatHpkeBuf"/> or <see cref="DecryptCredentialBundle"/>.
        /// </returns>
        /// <exception cref="InvalidOperationException">
        /// Wraps any underlying failure with the upstream message
        /// <c>"Unable to perform hpkeEncrypt: ..."</c>.
        /// </exception>
        public static byte[] HpkeEncrypt(HpkeEncryptParams parameters)
        {
            try
            {
                if (parameters == null) throw new ArgumentNullException(nameof(parameters));
                var plainTextBuf = parameters.PlainTextBuf
                                   ?? throw new ArgumentNullException(nameof(parameters.PlainTextBuf));
                var targetKeyBuf = parameters.TargetKeyBuf
                                   ?? throw new ArgumentNullException(nameof(parameters.TargetKeyBuf));

                var ephemeralKeyPair = GenerateP256KeyPair();
                var senderPrivBuf = Encoding.Uint8ArrayFromHexString(ephemeralKeyPair.PrivateKey);
                var senderPubBuf = Encoding.Uint8ArrayFromHexString(ephemeralKeyPair.PublicKeyUncompressed);

                var aad = BuildAdditionalAssociatedData(senderPubBuf, targetKeyBuf);
                // Pass the key bytes straight through. Round-tripping them via
                // Uint8ArrayToHexString minted an extra copy of the ephemeral
                // private key as an immutable, unclearable string.
                var ss = DeriveSS(targetKeyBuf, senderPrivBuf);
                var kemContext = GetKemContext(senderPubBuf, Encoding.Uint8ArrayToHexString(targetKeyBuf));

                var ikm = BuildLabeledIkm(Constants.LABEL_EAE_PRK_BYTES, ss, Constants.SUITE_ID_1_BYTES);
                var info = BuildLabeledInfo(Constants.LABEL_SHARED_SECRET_BYTES, kemContext, Constants.SUITE_ID_1_BYTES, 32);
                var sharedSecret = ExtractAndExpand(Array.Empty<byte>(), ikm, info, 32);

                ikm = BuildLabeledIkm(Constants.LABEL_SECRET_BYTES, Array.Empty<byte>(), Constants.SUITE_ID_2_BYTES);
                info = Constants.AES_KEY_INFO_BYTES;
                var key = ExtractAndExpand(sharedSecret, ikm, info, 32);

                info = Constants.IV_INFO_BYTES;
                var iv = ExtractAndExpand(sharedSecret, ikm, info, 12);

                var encryptedData = AesGcmEncrypt(plainTextBuf, key, iv, aad);
                var compressedSenderBuf = CompressRawPublicKey(senderPubBuf);
                return Encoding.ConcatUint8Arrays(compressedSenderBuf, encryptedData);
            }
            catch (Exception error) when (!IsPassThrough(error))
            {
                throw new InvalidOperationException(
                    "Unable to perform hpkeEncrypt: " + error.Message, error);
            }
        }

        /// <summary>
        /// HPKE additional associated data builder.
        /// Equivalent to upstream <c>crypto.ts buildAdditionalAssociatedData</c>.
        /// </summary>
        public static byte[] BuildAdditionalAssociatedData(byte[] senderPubBuf, byte[] receiverPubBuf)
        {
            return Encoding.ConcatUint8Arrays(senderPubBuf, receiverPubBuf);
        }

        /// <summary>
        /// Compress an uncompressed P-256 public key into 33 bytes.
        /// Equivalent to upstream <c>crypto.ts compressRawPublicKey</c>.
        /// </summary>
        /// <remarks>
        /// Upstream uses <c>slice(0, (1 + len) >>> 1)</c> then mutates the
        /// prefix byte based on the last byte's LSB. For a well-formed 65-byte
        /// SEC1 uncompressed key that yields the 33-byte
        /// <c>(0x02|0x03) || X</c> output, and this port is byte-identical to
        /// upstream on that input.
        /// <para>
        /// The permissive upstream slice semantics for every other length are
        /// deliberately NOT reproduced, because they yield a silently corrupt
        /// key for out-of-spec input: a bare 64-byte <c>X || Y</c> key (0x04
        /// prefix stripped) slices to 32 bytes and is returned as a
        /// "compressed key" with no error, and no counterparty can decode it.
        /// <see cref="Encoding.PointEncode"/> already validates the same way
        /// for the same operation.
        /// </para>
        /// </remarks>
        /// <exception cref="ArgumentException">
        /// The key is not exactly
        /// <see cref="Constants.UNCOMPRESSED_PUB_KEY_LENGTH_BYTES"/> bytes long
        /// or does not start with the SEC1 uncompressed-point prefix 0x04.
        /// </exception>
        public static byte[] CompressRawPublicKey(byte[] rawPublicKey)
        {
            if (rawPublicKey == null) throw new ArgumentNullException(nameof(rawPublicKey));

            // ================= BEGIN ITEM 2 BLOCK =================
            // Audit remediation item 2 (SHIPPING, revertible in isolation).
            // To revert: delete this block and restore the `len == 0` early
            // return that preceded it (see git history).
            if (rawPublicKey.Length != Constants.UNCOMPRESSED_PUB_KEY_LENGTH_BYTES)
            {
                throw new ArgumentException(
                    "failed to compress raw public key: expected 65 bytes, got "
                    + rawPublicKey.Length, nameof(rawPublicKey));
            }
            if (rawPublicKey[0] != 0x04)
            {
                throw new ArgumentException(
                    "failed to compress raw public key: expected SEC1 prefix 0x04",
                    nameof(rawPublicKey));
            }
            // ================== END ITEM 2 BLOCK ==================

            int len = rawPublicKey.Length;
            // Upstream: var compressedBytes = rawPublicKey.slice(0, (1 + len) >>> 1);
            int half = (1 + len) >> 1;
            var compressedBytes = new byte[half];
            Array.Copy(rawPublicKey, 0, compressedBytes, 0, half);
            // Upstream: compressedBytes[0] = 0x02 | (rawPublicKey[len - 1]! & 0x01);
            compressedBytes[0] = (byte)(0x02 | (rawPublicKey[len - 1] & 0x01));
            return compressedBytes;
        }

        /// <summary>
        /// Uncompress a 33-byte compressed public key into 65 bytes.
        /// Equivalent to upstream <c>crypto.ts uncompressRawPublicKey</c>.
        /// </summary>
        /// <param name="rawPublicKey">33-byte compressed key starting with 0x02 or 0x03.</param>
        /// <param name="curve">Curve identifier; defaults to <see cref="Curve.P256"/>.</param>
        public static byte[] UncompressRawPublicKey(byte[] rawPublicKey, Curve curve = Curve.P256)
        {
            if (rawPublicKey == null) throw new ArgumentNullException(nameof(rawPublicKey));
            if (rawPublicKey.Length != 33)
            {
                throw new ArgumentException("failed to uncompress raw public key: invalid length");
            }
            if (rawPublicKey[0] != 0x02 && rawPublicKey[0] != 0x03)
            {
                throw new ArgumentException("failed to uncompress raw public key: invalid prefix");
            }

            bool lsb = rawPublicKey[0] == 0x03;

            // x = BigInt("0x" + uint8ArrayToHexString(rawPublicKey.subarray(1)));
            var xBytes = new byte[32];
            Array.Copy(rawPublicKey, 1, xBytes, 0, 32);
            var x = new BigInteger(Encoding.Uint8ArrayToHexString(xBytes), 16);

            BigInteger p, a, b;
            if (curve == Curve.P256)
            {
                p = new BigInteger(CryptoConstants.P256_P);
                b = new BigInteger(CryptoConstants.P256_B, 16);
                a = p.Subtract(new BigInteger(CryptoConstants.P256_A_OFFSET));
            }
            else // Secp256k1
            {
                p = new BigInteger(
                    "fffffffffffffffffffffffffffffffffffffffffffffffffffffffefffffc2f", 16);
                a = BigInteger.ValueOf(0);
                b = BigInteger.ValueOf(7);
            }

            // rhs = ((x * x + a) * x + b) % p
            var x2 = x.Multiply(x).Mod(p);
            var x2PlusA = x2.Add(a).Mod(p);
            var rhs = x2PlusA.Multiply(x).Add(b).Mod(p);

            var y = Math.ModSqrt(rhs, p);
            if (lsb != y.TestBit(0))
            {
                y = p.Subtract(y).Mod(p);
            }

            // Defensive range check matches upstream "throw" intent for out-of-range output.
            if (x.SignValue < 0 || x.CompareTo(p) >= 0)
            {
                throw new InvalidOperationException("x is out of range");
            }
            if (y.SignValue < 0 || y.CompareTo(p) >= 0)
            {
                throw new InvalidOperationException("y is out of range");
            }

            var uncompressed = new byte[65];
            uncompressed[0] = 0x04;
            var xHexOut = x.ToString(16).ToLowerInvariant().PadLeft(64, '0');
            var yHexOut = y.ToString(16).ToLowerInvariant().PadLeft(64, '0');
            Array.Copy(Encoding.Uint8ArrayFromHexString(xHexOut), 0, uncompressed, 1, 32);
            Array.Copy(Encoding.Uint8ArrayFromHexString(yHexOut), 0, uncompressed, 33, 32);
            return uncompressed;
        }

        /// <summary>
        /// Encode the HPKE result <c>compressed(senderPub) || ciphertext</c>
        /// as the Turnkey import-bundle JSON envelope.
        /// Equivalent to upstream <c>crypto.ts formatHpkeBuf</c>.
        /// </summary>
        public static string FormatHpkeBuf(byte[] encryptedBuf)
        {
            if (encryptedBuf == null) throw new ArgumentNullException(nameof(encryptedBuf));
            // Upstream: encappedPublic := encryptedBuf.slice(0,33);
            //           ciphertext     := encryptedBuf.slice(33);
            // Upstream then uncompressRawPublicKey() the compressed part. If
            // the input is shorter than 33 bytes that uncompress call would
            // throw "invalid length". Mirror the same behavior: pass the
            // raw slice through uncompressRawPublicKey which enforces 33-byte
            // length itself.
            int compressedSize = CryptoConstants.COMPRESSED_PUBLIC_KEY_SIZE;
            int compressedTake = System.Math.Min(compressedSize, encryptedBuf.Length);
            var compressedEncappedPublic = new byte[compressedTake];
            Array.Copy(encryptedBuf, 0, compressedEncappedPublic, 0, compressedTake);

            var encappedPublicUncompressed = UncompressRawPublicKey(compressedEncappedPublic);

            int cipherLen = System.Math.Max(0, encryptedBuf.Length - compressedSize);
            var ciphertext = new byte[cipherLen];
            if (cipherLen > 0)
            {
                Array.Copy(encryptedBuf, compressedSize, ciphertext, 0, cipherLen);
            }

            var payload = new HpkeBundlePayload
            {
                EncappedPublic = Encoding.Uint8ArrayToHexString(encappedPublicUncompressed),
                Ciphertext = Encoding.Uint8ArrayToHexString(ciphertext),
            };
            return JsonSerializer.Serialize(payload, typeof(HpkeBundlePayload),
                TurnkeyJsonContext.JsCompatibleOptions);
        }

        #endregion

        #region turnkey.ts public surface

        /// <summary>
        /// Decrypt a Turnkey credential bundle.
        /// Equivalent to upstream <c>turnkey.ts decryptCredentialBundle</c>.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// Wraps any decryption / parse failure with the upstream message
        /// <c>"Error decrypting bundle: ..."</c>.
        /// </exception>
        public static string DecryptCredentialBundle(string encryptedCredentialBundle, string embeddedKey)
        {
            if (encryptedCredentialBundle == null)
                throw new ArgumentNullException(nameof(encryptedCredentialBundle));
            if (embeddedKey == null)
                throw new ArgumentNullException(nameof(embeddedKey));

            // Length bound before the O(n^2) base58 decode. This is
            // unauthenticated input: it is decoded before any checksum, HPKE or
            // signature step can reject it, so the decode itself is the first
            // attacker-reachable work. A real credential bundle is ~120
            // characters; the bound is two orders of magnitude of headroom.
            if (encryptedCredentialBundle.Length > MaxCredentialBundleLength)
            {
                throw new ArgumentException(
                    "encrypted credential bundle is too long: " + encryptedCredentialBundle.Length
                    + " characters, maximum is " + MaxCredentialBundleLength + ".",
                    nameof(encryptedCredentialBundle));
            }

            try
            {
                // Upstream uses bs58check.decode exclusively (NO raw bs58 fallback).
                var bundleBytes = Encoding.Base58CheckDecode(encryptedCredentialBundle);
                if (bundleBytes.Length <= 33)
                {
                    throw new InvalidOperationException(
                        "Bundle size " + bundleBytes.Length
                        + " is too low. Expecting a compressed public key (33 bytes) and an encrypted credential.");
                }

                var compressedEncappedKeyBuf = new byte[33];
                Array.Copy(bundleBytes, 0, compressedEncappedKeyBuf, 0, 33);
                var ciphertextBuf = new byte[bundleBytes.Length - 33];
                Array.Copy(bundleBytes, 33, ciphertextBuf, 0, ciphertextBuf.Length);

                var encappedKeyBuf = UncompressRawPublicKey(compressedEncappedKeyBuf);
                var decryptedData = HpkeDecrypt(new HpkeDecryptParams
                {
                    CiphertextBuf = ciphertextBuf,
                    EncappedKeyBuf = encappedKeyBuf,
                    ReceiverPriv = embeddedKey,
                });
                return Encoding.Uint8ArrayToHexString(decryptedData);
            }
            catch (Exception error) when (!(error is OutOfMemoryException))
            {
                throw new InvalidOperationException(
                    "\"Error decrypting bundle:\", " + error.Message, error);
            }
        }

        /// <summary>
        /// Encrypt a private key into a Turnkey import bundle.
        /// Equivalent to upstream <c>turnkey.ts encryptPrivateKeyToBundle</c>.
        /// </summary>
        public static string EncryptPrivateKeyToBundle(EncryptPrivateKeyToBundleParams parameters)
        {
            if (parameters == null) throw new ArgumentNullException(nameof(parameters));

            // Upstream order, exactly:
            //   1. JSON.parse(importBundle)
            //   2. plainTextBuf = decodeKey(privateKey, keyFormat)
            //   3. verifyEnclaveSignature(...)
            //   4. parse signed data, check organizationId / userId / targetPublic
            //   5. hpkeEncrypt + formatHpkeBuf
            // We delegate "required string" failures to the upstream operations
            // (JsonDocument.Parse, DecodeKey hex parse, etc.) instead of
            // pre-validating, so the error precedence matches upstream.
            if (parameters.ImportBundle == null)
            {
                throw new ArgumentNullException(nameof(parameters.ImportBundle));
            }
            if (parameters.PrivateKey == null)
            {
                throw new ArgumentNullException(nameof(parameters.PrivateKey));
            }
            using var bundleDoc = JsonDocument.Parse(parameters.ImportBundle);
            var parsedImportBundle = bundleDoc.RootElement;

            var plainTextBuf = DecodeKey(parameters.PrivateKey, parameters.KeyFormat);

            string? enclaveQuorumPublic = GetStringOrNull(parsedImportBundle, "enclaveQuorumPublic");
            string? dataSignature = GetStringOrNull(parsedImportBundle, "dataSignature");
            string? signedDataHex = GetStringOrNull(parsedImportBundle, "data");

            // CS0618: reading the deliberately-obsoleted test-only override is
            // the whole point of this call; the attribute exists to flag
            // *callers* who set it, not the SDK plumbing that honours it.
#pragma warning disable 618
            string? signerOverride = parameters.DangerouslyOverrideSignerPublicKey;
#pragma warning restore 618

            bool verified = VerifyEnclaveSignature(
                enclaveQuorumPublic,
                dataSignature,
                signedDataHex,
                signerOverride);
            if (!verified)
            {
                throw new InvalidOperationException(
                    "failed to verify enclave signature: " + parameters.ImportBundle);
            }

            var signedDataBytes = Encoding.Uint8ArrayFromHexString(signedDataHex!);
            using var signedDoc = JsonDocument.Parse(System.Text.Encoding.UTF8.GetString(signedDataBytes));
            var signedData = signedDoc.RootElement;

            string? orgId = GetStringOrNull(signedData, "organizationId");
            if (string.IsNullOrEmpty(orgId) || !string.Equals(orgId, parameters.OrganizationId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "organization id does not match expected value. Expected: " + parameters.OrganizationId
                    + ". Found: " + orgId + ".");
            }

            string? userId = GetStringOrNull(signedData, "userId");
            if (string.IsNullOrEmpty(userId) || !string.Equals(userId, parameters.UserId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "user id does not match expected value. Expected: " + parameters.UserId
                    + ". Found: " + userId + ".");
            }

            string? targetPublic = GetStringOrNull(signedData, "targetPublic");
            if (string.IsNullOrEmpty(targetPublic))
            {
                throw new InvalidOperationException("missing \"targetPublic\" in bundle signed data");
            }

            var targetKeyBuf = Encoding.Uint8ArrayFromHexString(targetPublic!);
            var privateKeyBundle = HpkeEncrypt(new HpkeEncryptParams
            {
                PlainTextBuf = plainTextBuf,
                TargetKeyBuf = targetKeyBuf,
            });
            return FormatHpkeBuf(privateKeyBundle);
        }

        /// <summary>
        /// Decrypt a Turnkey export bundle.
        /// Equivalent to upstream <c>turnkey.ts decryptExportBundle</c>.
        /// </summary>
        public static string DecryptExportBundle(DecryptExportBundleParams parameters)
        {
            if (parameters == null) throw new ArgumentNullException(nameof(parameters));
            if (parameters.ExportBundle == null)
                throw new ArgumentNullException(nameof(parameters.ExportBundle));

            // Upstream order, exactly:
            //   1. enter try
            //   2. JSON.parse(exportBundle)
            //   3. verifyEnclaveSignature(...)
            //   4. parse signed data, check organizationId, encappedPublic
            //   5. hpkeDecrypt
            //   6. format output (SOLANA / mnemonic / hex)
            //   catch -> "Error decrypting bundle: ..."
            try
            {
                using var bundleDoc = JsonDocument.Parse(parameters.ExportBundle);
                var parsedExportBundle = bundleDoc.RootElement;

                string? enclaveQuorumPublic = GetStringOrNull(parsedExportBundle, "enclaveQuorumPublic");
                string? dataSignature = GetStringOrNull(parsedExportBundle, "dataSignature");
                string? dataHex = GetStringOrNull(parsedExportBundle, "data");

                // CS0618: see the matching note in EncryptPrivateKeyToBundle.
#pragma warning disable 618
                string? signerOverride = parameters.DangerouslyOverrideSignerPublicKey;
#pragma warning restore 618

                bool verified = VerifyEnclaveSignature(
                    enclaveQuorumPublic,
                    dataSignature,
                    dataHex,
                    signerOverride);
                if (!verified)
                {
                    throw new InvalidOperationException(
                        "failed to verify enclave signature: " + parameters.ExportBundle);
                }

                var signedDataBytes = Encoding.Uint8ArrayFromHexString(dataHex!);
                using var signedDoc = JsonDocument.Parse(System.Text.Encoding.UTF8.GetString(signedDataBytes));
                var signedData = signedDoc.RootElement;

                string? bundleOrgId = GetStringOrNull(signedData, "organizationId");
                if (string.IsNullOrEmpty(bundleOrgId)
                    || !string.Equals(bundleOrgId, parameters.OrganizationId, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        "organization id does not match expected value. Expected: " + parameters.OrganizationId
                        + ". Found: " + bundleOrgId + ".");
                }

                string? encappedPublic = GetStringOrNull(signedData, "encappedPublic");
                if (string.IsNullOrEmpty(encappedPublic))
                {
                    throw new InvalidOperationException("missing \"encappedPublic\" in bundle signed data");
                }
                string? ciphertextStr = GetStringOrNull(signedData, "ciphertext");

                var encappedKeyBuf = Encoding.Uint8ArrayFromHexString(encappedPublic!);
                var ciphertextBuf = Encoding.Uint8ArrayFromHexString(ciphertextStr!);

                var decryptedData = HpkeDecrypt(new HpkeDecryptParams
                {
                    CiphertextBuf = ciphertextBuf,
                    EncappedKeyBuf = encappedKeyBuf,
                    ReceiverPriv = parameters.EmbeddedKey,
                });

                try
                {
                    if (string.Equals(parameters.KeyFormat, "SOLANA", StringComparison.Ordinal)
                        && !parameters.ReturnMnemonic)
                    {
                        if (decryptedData.Length != 32)
                        {
                            throw new InvalidOperationException(
                                "invalid private key length. Expected 32 bytes. Got " + decryptedData.Length + ".");
                        }
                        // Derive Ed25519 public key from the 32-byte seed via BouncyCastle.
                        var ed25519PrivKey = new Ed25519PrivateKeyParameters(decryptedData, 0);
                        var publicKeyBytes = ed25519PrivKey.GeneratePublicKey().GetEncoded();
                        if (publicKeyBytes.Length != 32)
                        {
                            throw new InvalidOperationException(
                                "invalid public key length. Expected 32 bytes. Got " + publicKeyBytes.Length + ".");
                        }
                        var concatenated = new byte[64];
                        try
                        {
                            Array.Copy(decryptedData, 0, concatenated, 0, 32);
                            Array.Copy(publicKeyBytes, 0, concatenated, 32, 32);
                            return Encoding.Base58Encode(concatenated);
                        }
                        finally
                        {
                            // Full Solana keypair (seed || public key).
                            CryptographicOperations.ZeroMemory(concatenated);
                        }
                    }

                    if (parameters.ReturnMnemonic)
                    {
                        // Strict UTF-8 decode. Encoding.HexToAscii widens each
                        // byte to a char (latin-1), which corrupts every
                        // non-English BIP-39 wordlist — the Japanese list is 3
                        // bytes per character, so each character came back as
                        // three mojibake chars. Pure-ASCII mnemonics are
                        // unaffected, so the pinned English vector is
                        // byte-identical either way.
                        return StrictUtf8.GetString(decryptedData);
                    }
                    return Encoding.Uint8ArrayToHexString(decryptedData);
                }
                finally
                {
                    // decryptedData is the exported seed phrase / private key.
                    CryptographicOperations.ZeroMemory(decryptedData);
                }
            }
            catch (Exception error) when (!(error is OutOfMemoryException))
            {
                throw new InvalidOperationException(
                    "Error decrypting bundle: " + error.Message, error);
            }
        }

        /// <summary>
        /// Verify the ECDSA signature on a Turnkey session JWT.
        /// Equivalent to upstream <c>turnkey.ts verifySessionJwtSignature</c>.
        /// </summary>
        /// <param name="jwt">The JWT to verify.</param>
        /// <param name="dangerouslyOverrideNotarizerPublicKey">
        /// Optional hex-encoded uncompressed P-256 public key to verify
        /// against. Use for tests only; defaults to the production
        /// notarizer key.
        /// </param>
        /// <returns><c>true</c> if the signature is valid for the given key.</returns>
        /// <exception cref="InvalidOperationException">Thrown when the JWT is malformed (missing parts).</exception>
        public static bool VerifySessionJwtSignature(
            string jwt,
            string? dangerouslyOverrideNotarizerPublicKey = null)
        {
            if (jwt == null) throw new ArgumentNullException(nameof(jwt));

            string notarizerKeyHex =
                dangerouslyOverrideNotarizerPublicKey ?? Constants.PRODUCTION_NOTARIZER_SIGN_PUBLIC_KEY;

            var parts = jwt.Split('.');
            // Upstream: const [a, b, sig] = jwt.split("."); if (!sig) throw new Error(...)
            if (parts.Length < 3 || string.IsNullOrEmpty(parts[2]))
            {
                throw new InvalidOperationException("invalid JWT: need 3 parts");
            }

            string headerB64 = parts[0];
            string payloadB64 = parts[1];
            string signatureB64 = parts[2];
            string signingInput = headerB64 + "." + payloadB64;

            byte[] msgDigest;
            using (var sha256 = SHA256.Create())
            {
                var h1 = sha256.ComputeHash(System.Text.Encoding.UTF8.GetBytes(signingInput));
                msgDigest = sha256.ComputeHash(h1);
            }

            byte[] signature;
            try
            {
                signature = Base64UrlDecode(signatureB64);
            }
            catch (FormatException)
            {
                // A malformed signature segment is an unverified signature,
                // not an exceptional condition for a bool-returning verify.
                // Previously this leaked an undeclared FormatException.
                return false;
            }

            var publicKey = Encoding.Uint8ArrayFromHexString(notarizerKeyHex);
            return VerifyP256RawSignature(publicKey, signature, msgDigest);
        }

        /// <summary>
        /// Full validation of a Turnkey session JWT: signature, structure and
        /// the time-based claims.
        /// </summary>
        /// <remarks>
        /// <see cref="VerifySessionJwtSignature"/> answers exactly one
        /// question — "was this signed by the notarizer?" — and is kept
        /// byte-for-byte faithful to upstream, including upstream's acceptance
        /// of a token carrying more than three segments. It says nothing about
        /// whether the session is still live, so on its own it will happily
        /// accept a JWT that expired months ago. This class is the
        /// accept/reject decision built on top of it.
        /// </remarks>
        public static class SessionJwt
        {
            /// <summary>
            /// The claim set of a session JWT that passed
            /// <see cref="Validate"/>. Only ever produced for a token whose
            /// signature verified.
            /// </summary>
            public class Claims
            {
                /// <summary>Turnkey organization id (<c>organization_id</c>).</summary>
                public string? OrganizationId { get; set; }

                /// <summary>Turnkey user id (<c>user_id</c>).</summary>
                public string? UserId { get; set; }

                /// <summary>Session public key, compressed P-256 hex (<c>public_key</c>).</summary>
                public string? PublicKey { get; set; }

                /// <summary>Session type, e.g. <c>SESSION_TYPE_READ_WRITE</c>.</summary>
                public string? SessionType { get; set; }

                /// <summary>Expiry from the required <c>exp</c> claim.</summary>
                public DateTimeOffset ExpiresAt { get; set; }

                /// <summary>Start of validity from the optional <c>nbf</c> claim.</summary>
                public DateTimeOffset? NotBefore { get; set; }

                /// <summary>Issue time from the optional <c>iat</c> claim.</summary>
                public DateTimeOffset? IssuedAt { get; set; }

                /// <summary>
                /// The decoded payload segment verbatim, for claims this type
                /// does not model.
                /// </summary>
                public string PayloadJson { get; set; } = string.Empty;
            }

            /// <summary>
            /// Verifies the notarizer signature and enforces the structural and
            /// time-based constraints, returning the claims on success.
            /// </summary>
            /// <param name="jwt">The compact-serialization JWT to validate.</param>
            /// <param name="clockSkew">
            /// Allowance for clock drift between this host and the notarizer,
            /// applied to both <c>exp</c> and <c>nbf</c>. Defaults to
            /// <see cref="TimeSpan.Zero"/>.
            /// </param>
            /// <param name="dangerouslyOverrideNotarizerPublicKey">
            /// Test-only notarizer key override, forwarded to
            /// <see cref="VerifySessionJwtSignature"/>. Leave null in
            /// production so the pinned notarizer key is used.
            /// </param>
            /// <returns>The validated claims.</returns>
            /// <exception cref="ArgumentNullException"><paramref name="jwt"/> is null.</exception>
            /// <exception cref="ArgumentOutOfRangeException"><paramref name="clockSkew"/> is negative.</exception>
            /// <exception cref="InvalidOperationException">
            /// The token is malformed, its signature does not verify, it has
            /// expired, or it is not yet valid.
            /// </exception>
            public static Claims Validate(
                string jwt,
                TimeSpan? clockSkew = null,
                string? dangerouslyOverrideNotarizerPublicKey = null)
            {
                if (jwt == null) throw new ArgumentNullException(nameof(jwt));

                var skew = clockSkew ?? TimeSpan.Zero;
                if (skew < TimeSpan.Zero)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(clockSkew), "clock skew must not be negative");
                }

                // EXACTLY three segments. VerifySessionJwtSignature preserves
                // upstream's `parts.length < 3`, under which "header.payload.sig.junk"
                // verifies true against the same signature as
                // "header.payload.sig" — a second wire spelling of one token.
                var parts = jwt.Split('.');
                if (parts.Length != 3)
                {
                    throw new InvalidOperationException(
                        "invalid JWT: expected exactly 3 segments, got " + parts.Length);
                }
                if (parts[0].Length == 0 || parts[1].Length == 0 || parts[2].Length == 0)
                {
                    throw new InvalidOperationException("invalid JWT: empty segment");
                }

                // Signature first: no claim is read out of an unverified token.
                // Note the header's "alg" is never consulted — the notarizer
                // key is pinned to P-256 — so algorithm confusion is not
                // reachable here.
                if (!VerifySessionJwtSignature(jwt, dangerouslyOverrideNotarizerPublicKey))
                {
                    throw new InvalidOperationException("invalid JWT: signature verification failed");
                }

                string payloadJson;
                try
                {
                    payloadJson = StrictUtf8.GetString(Base64UrlDecode(parts[1]));
                }
                catch (Exception error) when (
                    error is FormatException || error is System.Text.DecoderFallbackException)
                {
                    throw new InvalidOperationException(
                        "invalid JWT: payload segment is not canonical base64url UTF-8", error);
                }

                JsonElement root;
                JsonDocument doc;
                try
                {
                    doc = JsonDocument.Parse(payloadJson);
                }
                catch (JsonException error)
                {
                    throw new InvalidOperationException("invalid JWT: payload is not valid JSON", error);
                }

                using (doc)
                {
                    root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object)
                    {
                        throw new InvalidOperationException("invalid JWT: payload is not a JSON object");
                    }

                    var now = DateTimeOffset.UtcNow;
                    var claims = new Claims
                    {
                        OrganizationId = GetStringOrNull(root, "organization_id"),
                        UserId = GetStringOrNull(root, "user_id"),
                        PublicKey = GetStringOrNull(root, "public_key"),
                        SessionType = GetStringOrNull(root, "session_type"),
                        PayloadJson = payloadJson,
                    };

                    // nbf is optional, but a present-but-malformed nbf must be
                    // rejected rather than silently ignored: treating a garbage
                    // not-before as absent would bypass the enforcement this
                    // method advertises.
                    switch (ReadNumericDate(root, "nbf", out var notBefore))
                    {
                        case NumericDateClaim.Malformed:
                            throw new InvalidOperationException(
                                "invalid JWT: \"nbf\" claim is present but not a valid NumericDate");
                        case NumericDateClaim.Present:
                            claims.NotBefore = notBefore;
                            if (now + skew < notBefore)
                            {
                                throw new InvalidOperationException(
                                    "JWT is not yet valid: nbf is " + notBefore.ToUnixTimeSeconds()
                                    + ", now is " + now.ToUnixTimeSeconds() + ".");
                            }
                            break;
                    }

                    // iat is informational, but apply the same rule: a present
                    // claim that is not a valid NumericDate is malformed, not
                    // absent.
                    switch (ReadNumericDate(root, "iat", out var issuedAt))
                    {
                        case NumericDateClaim.Malformed:
                            throw new InvalidOperationException(
                                "invalid JWT: \"iat\" claim is present but not a valid NumericDate");
                        case NumericDateClaim.Present:
                            claims.IssuedAt = issuedAt;
                            break;
                    }

                    // exp is required: a session token with no expiry is a
                    // permanent credential. Both absent and malformed fail here.
                    if (ReadNumericDate(root, "exp", out var expiresAt) != NumericDateClaim.Present)
                    {
                        throw new InvalidOperationException(
                            "invalid JWT: missing or non-numeric \"exp\" claim");
                    }
                    claims.ExpiresAt = expiresAt;
                    if (now - skew >= expiresAt)
                    {
                        throw new InvalidOperationException(
                            "JWT expired: exp is " + expiresAt.ToUnixTimeSeconds()
                            + ", now is " + now.ToUnixTimeSeconds() + ".");
                    }

                    return claims;
                }
            }

            /// <summary>Outcome of reading an RFC 7519 NumericDate claim.</summary>
            private enum NumericDateClaim
            {
                /// <summary>The claim is not present at all.</summary>
                Absent,

                /// <summary>
                /// The claim is present but is not an integer NumericDate within
                /// <see cref="DateTimeOffset"/>'s range. The caller must decide
                /// whether to reject; it must not be conflated with
                /// <see cref="Absent"/>.
                /// </summary>
                Malformed,

                /// <summary>The claim is present and valid.</summary>
                Present,
            }

            /// <summary>
            /// Reads an RFC 7519 NumericDate claim, distinguishing an absent
            /// claim from a present-but-malformed one. RFC 7519 §2 defines
            /// NumericDate as a JSON number and explicitly permits non-integer
            /// (fractional-second) values, so any finite JSON number is accepted
            /// with fractional precision. A non-number, a non-finite value, or a
            /// value outside <see cref="DateTimeOffset"/>'s range is
            /// <see cref="NumericDateClaim.Malformed"/>, not absent.
            /// </summary>
            private static NumericDateClaim ReadNumericDate(JsonElement root, string name, out DateTimeOffset value)
            {
                value = default;
                if (!root.TryGetProperty(name, out var element))
                {
                    return NumericDateClaim.Absent;
                }
                if (element.ValueKind != JsonValueKind.Number
                    || !element.TryGetDouble(out double seconds)
                    || !double.IsFinite(seconds))
                {
                    return NumericDateClaim.Malformed;
                }
                try
                {
                    value = DateTimeOffset.UnixEpoch.AddSeconds(seconds);
                }
                catch (ArgumentOutOfRangeException)
                {
                    return NumericDateClaim.Malformed;
                }
                return NumericDateClaim.Present;
            }
        }

        #endregion

        #region Email OTP helpers (turnkey.ts, @turnkey/crypto@2.15.0)

        /// <summary>
        /// Encrypt an OTP code and a client public key to the target key in an
        /// OTP encryption target bundle. Equivalent to upstream
        /// <c>turnkey.ts encryptOtpCodeToBundle</c> in
        /// <c>@turnkey/crypto@2.15.0</c>.
        /// </summary>
        /// <remarks>
        /// <para>The bundle is the signed <c>{ enclaveQuorumPublic,
        /// dataSignature, data }</c> JSON that Turnkey returns from the OTP init
        /// activity. Its <c>enclaveQuorumPublic</c> must equal the TLS fetcher
        /// signing key exactly, and <c>dataSignature</c> must be a valid DER
        /// ECDSA signature over <c>SHA-256(data)</c> by that key, before
        /// anything is encrypted. The signer rotation set never applies here.</para>
        /// <para>The plaintext is the UTF-8 JSON
        /// <c>{"otp_code":"&lt;code&gt;","public_key":"&lt;publicKey&gt;"}</c>,
        /// HPKE-encrypted to <c>targetPublic</c> from the signed data, and the
        /// result is returned in the <see cref="FormatHpkeBuf"/> format.</para>
        /// </remarks>
        /// <param name="otpCode">The OTP code the user entered.</param>
        /// <param name="otpEncryptionTargetBundle">The signed target bundle from OTP init.</param>
        /// <param name="publicKey">
        /// Compressed hex session public key to bind into the bundle. Turnkey
        /// binds the verification token it issues to this key.
        /// </param>
        /// <param name="dangerouslyOverrideSignerPublicKey">
        /// Test-only override for the TLS fetcher signing key. Leave null in
        /// production so <see cref="Constants.PRODUCTION_TLS_FETCHER_SIGN_PUBLIC_KEY"/>
        /// is used. Never set it from configuration or other untrusted input.
        /// </param>
        /// <returns>The encrypted OTP bundle (JSON with <c>encappedPublic</c> and <c>ciphertext</c>).</returns>
        /// <exception cref="ArgumentNullException">A required argument is null.</exception>
        /// <exception cref="ArgumentException">
        /// <paramref name="otpCode"/> or <paramref name="publicKey"/> has an
        /// unpaired surrogate (ill-formed UTF-16).
        /// </exception>
        /// <exception cref="JsonException">
        /// The bundle or its signed data is not valid JSON, including a bundle
        /// string with an unpaired surrogate (ill-formed UTF-16).
        /// </exception>
        /// <exception cref="InvalidOperationException">
        /// The bundle is not signed by the expected key, its signature does not
        /// verify, or its signed data has no <c>targetPublic</c>.
        /// </exception>
        public static string EncryptOtpCodeToBundle(
            string otpCode,
            string otpEncryptionTargetBundle,
            string publicKey,
            string? dangerouslyOverrideSignerPublicKey = null)
        {
            if (otpCode == null) throw new ArgumentNullException(nameof(otpCode));
            if (otpEncryptionTargetBundle == null) throw new ArgumentNullException(nameof(otpEncryptionTargetBundle));
            if (publicKey == null) throw new ArgumentNullException(nameof(publicKey));
            // JS JSON.stringify escapes an unpaired surrogate as \uXXXX, but
            // System.Text.Json replaces it with U+FFFD, so the enclave would
            // receive a different code. Reject it up front, as Http does for
            // signed request bodies.
            RequireWellFormedOtpInput(otpCode, nameof(otpCode));
            RequireWellFormedOtpInput(publicKey, nameof(publicKey));

            // A JSON decoder that keeps "\ud800" as a lone surrogate (some
            // Unity decoders and Newtonsoft do) can hand us a bundle string
            // that JsonDocument.Parse rejects with an ArgumentException. That
            // is a bad bundle, not a bad argument from the caller, so report
            // it as the documented JsonException.
            int bundleSurrogate = Http.IndexOfUnpairedSurrogate(otpEncryptionTargetBundle);
            if (bundleSurrogate >= 0)
            {
                throw new JsonException(
                    "OTP encryption target bundle is not valid JSON: it has an "
                    + "unpaired surrogate (ill-formed UTF-16) at index " + bundleSurrogate + ".");
            }

            // Upstream order, exactly:
            //   1. JSON.parse(otpEncryptionTargetBundle)
            //   2. verifyEnclaveSignature(..., override ?? PRODUCTION_TLS_FETCHER_SIGN_PUBLIC_KEY)
            //   3. parse signed data, read targetPublic
            //   4. hpkeEncrypt({ otp_code, public_key }) + formatHpkeBuf
            using var bundleDoc = JsonDocument.Parse(otpEncryptionTargetBundle);
            var parsedBundle = bundleDoc.RootElement;

            string? enclaveQuorumPublic = GetStringOrNull(parsedBundle, "enclaveQuorumPublic");
            string? dataSignature = GetStringOrNull(parsedBundle, "dataSignature");
            string? signedDataHex = GetStringOrNull(parsedBundle, "data");

            // An explicit expected key is always passed, so VerifyEnclaveSignature
            // compares enclaveQuorumPublic against exactly this key (no signer
            // rotation set) and throws on a mismatch before it checks the
            // signature.
            bool verified = VerifyEnclaveSignature(
                enclaveQuorumPublic,
                dataSignature,
                signedDataHex,
                dangerouslyOverrideSignerPublicKey ?? Constants.PRODUCTION_TLS_FETCHER_SIGN_PUBLIC_KEY);
            if (!verified)
            {
                throw new InvalidOperationException(
                    "OTP encryption target bundle signature verification failed");
            }

            var signedDataBytes = Encoding.Uint8ArrayFromHexString(signedDataHex!);
            using var signedDoc = JsonDocument.Parse(System.Text.Encoding.UTF8.GetString(signedDataBytes));
            string? targetPublic = GetStringOrNull(signedDoc.RootElement, "targetPublic");
            if (string.IsNullOrEmpty(targetPublic))
            {
                throw new InvalidOperationException(
                    "missing \"targetPublic\" in OTP encryption target bundle signed data");
            }
            var targetKeyBuf = Encoding.Uint8ArrayFromHexString(targetPublic!);

            // JSON.stringify({ otp_code: otpCode, public_key: publicKey }):
            // this key order, no whitespace, and escaping that parses back to
            // the same values. The bytes can differ: astral-plane characters
            // and U+2028/U+2029 are escaped here, while JSON.stringify writes
            // them raw (see TurnkeyJsonContext.cs). Unpaired surrogates, the
            // one lossy case, were rejected above.
            //
            // Utf8JsonWriter writes straight into this buffer, so no copy is left
            // behind for values that need no JSON escaping, such as an OTP code
            // or a hex public key (escaped values pass through a temporary buffer
            // that cannot be cleared from here). The otpCode and publicKey
            // strings themselves cannot be erased.
            //
            // The capacity covers the worst-case escaped length plus the writer's
            // growth request, so the buffer is never reallocated, which would
            // abandon an uncleared copy.
            var plainTextWriter = new ArrayBufferWriter<byte>(
                OtpPlaintextGrowthHint + 64 + 6 * (otpCode.Length + publicKey.Length));
            byte[]? plainTextBuf = null;
            try
            {
                using (var writer = new Utf8JsonWriter(
                    plainTextWriter, new JsonWriterOptions { Encoder = TurnkeyJsonContext.JsCompatibleEncoder }))
                {
                    writer.WriteStartObject();
                    writer.WriteString("otp_code", otpCode);
                    writer.WriteString("public_key", publicKey);
                    writer.WriteEndObject();
                }
                plainTextBuf = plainTextWriter.WrittenSpan.ToArray();

                var encryptedBuf = HpkeEncrypt(new HpkeEncryptParams
                {
                    PlainTextBuf = plainTextBuf,
                    TargetKeyBuf = targetKeyBuf,
                });
                return FormatHpkeBuf(encryptedBuf);
            }
            finally
            {
                // The plaintext carries the OTP code.
                plainTextWriter.Clear();
                if (plainTextBuf != null)
                {
                    CryptographicOperations.ZeroMemory(plainTextBuf);
                }
            }
        }

        // The shared Http gate says "cannot sign a request", which is wrong
        // here: this method signs nothing and sends nothing.
        private static void RequireWellFormedOtpInput(string value, string parameterName)
        {
            int index = Http.IndexOfUnpairedSurrogate(value);
            if (index < 0)
            {
                return;
            }

            // The value is not echoed: it is an OTP code or a session key.
            throw new ArgumentException(
                "cannot encrypt an OTP code bundle containing ill-formed UTF-16: "
                + parameterName + " has an unpaired surrogate at index " + index
                + ". System.Text.Json would replace it with U+FFFD, so the "
                + "enclave would not receive the value supplied.",
                parameterName);
        }

        /// <summary>
        /// Claims of an OTP verification token that passed
        /// <see cref="VerifyOtpVerificationToken(string, string?)"/>. Mirrors
        /// upstream <c>VerificationTokenClaims</c>; every member is a required,
        /// non-empty string claim.
        /// </summary>
        public class VerificationTokenClaims
        {
            /// <summary>Verification token id (<c>id</c>).</summary>
            public string Id { get; set; } = string.Empty;

            /// <summary>Verification type, e.g. <c>OTP_TYPE_EMAIL</c> (<c>verification_type</c>).</summary>
            public string VerificationType { get; set; } = string.Empty;

            /// <summary>The email address or phone number the OTP was sent to (<c>contact</c>).</summary>
            public string Contact { get; set; } = string.Empty;

            /// <summary>Turnkey organization id (<c>organization_id</c>).</summary>
            public string OrganizationId { get; set; } = string.Empty;

            /// <summary>
            /// The client public key bound into the encrypted OTP bundle
            /// (<c>public_key</c>).
            /// </summary>
            public string PublicKey { get; set; } = string.Empty;

            /// <summary>
            /// Expiry as a millisecond Unix epoch string (<c>exp</c>), not an
            /// RFC 7519 NumericDate in seconds.
            /// </summary>
            public string Exp { get; set; } = string.Empty;

            /// <summary>The decoded payload segment verbatim, for claims this type does not model.</summary>
            public string PayloadJson { get; set; } = string.Empty;
        }

        /// <summary>
        /// Verify an OTP verification token and return its claims. Equivalent
        /// to upstream <c>turnkey.ts verifyOtpVerificationToken</c> in
        /// <c>@turnkey/crypto@2.15.0</c>, including its expiry check.
        /// </summary>
        /// <remarks>
        /// <para>OTP verification tokens are standard ES256 JWTs: the header
        /// must be <c>alg = ES256</c> and <c>typ = JWT</c>, and the signature is
        /// a raw <c>r || s</c> P-256 ECDSA signature over a single
        /// <c>SHA-256(header.payload)</c> (session JWTs use a double hash
        /// instead). The required claims are <c>id</c>,
        /// <c>verification_type</c>, <c>contact</c>, <c>organization_id</c>,
        /// <c>public_key</c> and <c>exp</c>.</para>
        /// <para>This method does not compare <c>contact</c> or
        /// <c>public_key</c> with anything. A login flow must check that they
        /// equal the email the user entered and the session public key it
        /// encrypted into the OTP bundle.</para>
        /// </remarks>
        /// <param name="jwt">The verification token.</param>
        /// <param name="dangerouslyOverrideSignerPublicKey">
        /// Test-only override for the TLS fetcher signing key. Leave null in
        /// production so <see cref="Constants.PRODUCTION_TLS_FETCHER_SIGN_PUBLIC_KEY"/>
        /// is used. Never set it from configuration or other untrusted input.
        /// </param>
        /// <returns>The verified claims.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="jwt"/> is null.</exception>
        /// <exception cref="InvalidOperationException">
        /// The token is malformed, has an unsupported header, its signature
        /// does not verify, a required claim is missing, <c>exp</c> is not a
        /// number, or it has expired.
        /// </exception>
        public static VerificationTokenClaims VerifyOtpVerificationToken(
            string jwt,
            string? dangerouslyOverrideSignerPublicKey = null)
        {
            return VerifyOtpVerificationToken(jwt, checkExpiry: true, dangerouslyOverrideSignerPublicKey);
        }

        /// <summary>
        /// Same as <see cref="VerifyOtpVerificationToken(string, string?)"/>,
        /// with the expiry check optional.
        /// </summary>
        /// <remarks>
        /// Pass <paramref name="checkExpiry"/> <c>false</c> in a client that
        /// cannot trust its own clock, such as a game on a player's device,
        /// when the server that consumes the token and Turnkey both reject an
        /// expired token anyway. <c>exp</c> is still required and must still be
        /// a number. Not part of upstream; this is a C# adaptation.
        /// <para>Security: with <paramref name="checkExpiry"/> <c>false</c>, an
        /// expired token passes this method. Pass <c>false</c> only when every
        /// server that accepts the token checks <c>exp</c> itself. If clock skew
        /// is the only concern, keep the check on.</para>
        /// <para>Like the other overload, this method does not compare
        /// <c>contact</c> or <c>public_key</c> with anything. A login flow must
        /// check that they equal the email the user entered and the session
        /// public key it encrypted into the OTP bundle. Otherwise a malicious or
        /// compromised server can return a genuine token for another account,
        /// bound to this session's key, and the user signs in to that
        /// account.</para>
        /// </remarks>
        /// <param name="jwt">The verification token.</param>
        /// <param name="checkExpiry">Whether to reject a token whose <c>exp</c> is in the past.</param>
        /// <param name="dangerouslyOverrideSignerPublicKey">
        /// Test-only override for the TLS fetcher signing key. Leave null in
        /// production so <see cref="Constants.PRODUCTION_TLS_FETCHER_SIGN_PUBLIC_KEY"/>
        /// is used. Never set it from configuration or other untrusted input.
        /// </param>
        /// <returns>The verified claims.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="jwt"/> is null.</exception>
        /// <exception cref="InvalidOperationException">See <see cref="VerifyOtpVerificationToken(string, string?)"/>.</exception>
        public static VerificationTokenClaims VerifyOtpVerificationToken(
            string jwt,
            bool checkExpiry,
            string? dangerouslyOverrideSignerPublicKey = null)
        {
            if (jwt == null) throw new ArgumentNullException(nameof(jwt));

            string signerKeyHex =
                dangerouslyOverrideSignerPublicKey ?? Constants.PRODUCTION_TLS_FETCHER_SIGN_PUBLIC_KEY;

            // 1. split JWT + verify header (standard ES256 JWT)
            var parts = jwt.Split('.');
            if (parts.Length != 3)
            {
                throw new InvalidOperationException("invalid JWT: need 3 parts");
            }
            string headerB64 = parts[0];
            string payloadB64 = parts[1];
            string signatureB64 = parts[2];
            string signingInput = headerB64 + "." + payloadB64;

            // Pin alg/typ before the signature check, as upstream does, so a
            // token with another alg ("none", "HS256") fails with a clear error.
            string? alg;
            string? typ;
            using (var headerDoc = ParseJwtJsonSegment(headerB64, "header"))
            {
                alg = GetStringOrNull(headerDoc.RootElement, "alg");
                typ = GetStringOrNull(headerDoc.RootElement, "typ");
            }
            if (!string.Equals(alg, "ES256", StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "OTP verification token has unsupported alg (expected 'ES256'): " + (alg ?? "undefined"));
            }
            if (!string.Equals(typ, "JWT", StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "OTP verification token has unsupported typ (expected 'JWT'): " + (typ ?? "undefined"));
            }

            // 2. sha256(header.payload): standard ES256, single hash
            byte[] msgDigest;
            using (var sha256 = SHA256.Create())
            {
                msgDigest = sha256.ComputeHash(System.Text.Encoding.UTF8.GetBytes(signingInput));
            }

            // 3-5. decode the raw r||s signature and verify it
            byte[] signature;
            try
            {
                signature = Base64UrlDecode(signatureB64);
            }
            catch (FormatException error)
            {
                throw new InvalidOperationException("OTP verification token signature is invalid", error);
            }
            var publicKey = Encoding.Uint8ArrayFromHexString(signerKeyHex);
            if (!VerifyP256RawSignature(publicKey, signature, msgDigest))
            {
                throw new InvalidOperationException("OTP verification token signature is invalid");
            }

            // 6. decode and validate claims
            string payloadJson;
            try
            {
                payloadJson = StrictUtf8.GetString(Base64UrlDecode(payloadB64));
            }
            catch (Exception error) when (
                error is FormatException || error is System.Text.DecoderFallbackException)
            {
                throw new InvalidOperationException(
                    "invalid JWT: payload segment is not canonical base64url UTF-8", error);
            }

            VerificationTokenClaims claims;
            JsonDocument payloadDoc;
            try
            {
                payloadDoc = JsonDocument.Parse(payloadJson);
            }
            catch (JsonException error)
            {
                throw new InvalidOperationException("invalid JWT: payload is not valid JSON", error);
            }
            using (payloadDoc)
            {
                var root = payloadDoc.RootElement;
                claims = new VerificationTokenClaims
                {
                    Id = RequireOtpTokenClaim(root, "id"),
                    VerificationType = RequireOtpTokenClaim(root, "verification_type"),
                    Contact = RequireOtpTokenClaim(root, "contact"),
                    OrganizationId = RequireOtpTokenClaim(root, "organization_id"),
                    PublicKey = RequireOtpTokenClaim(root, "public_key"),
                    Exp = RequireOtpTokenClaim(root, "exp"),
                    PayloadJson = payloadJson,
                };
            }

            // 7. enforce expiry (exp is a millisecond-epoch string)
            if (!TryParseJsNumber(claims.Exp, out double expMs) || !double.IsFinite(expMs))
            {
                throw new InvalidOperationException("OTP verification token has an invalid 'exp' claim");
            }
            if (checkExpiry && expMs < DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            {
                throw new InvalidOperationException("OTP verification token has expired");
            }

            return claims;
        }

        /// <summary>
        /// Decode a JWT segment as strict base64url UTF-8 JSON. The caller owns
        /// the returned document.
        /// </summary>
        private static JsonDocument ParseJwtJsonSegment(string segment, string name)
        {
            try
            {
                return JsonDocument.Parse(StrictUtf8.GetString(Base64UrlDecode(segment)));
            }
            catch (Exception error) when (
                error is FormatException
                || error is System.Text.DecoderFallbackException
                || error is JsonException)
            {
                throw new InvalidOperationException(
                    "invalid JWT: " + name + " segment is not base64url UTF-8 JSON", error);
            }
        }

        /// <summary>
        /// Upstream: <c>if (!claims[field] || typeof claims[field] !== "string") throw</c>.
        /// </summary>
        private static string RequireOtpTokenClaim(JsonElement root, string name)
        {
            string? value = GetStringOrNull(root, name);
            if (string.IsNullOrEmpty(value))
            {
                throw new InvalidOperationException(
                    "OTP verification token missing required '" + name + "' claim");
            }
            return value!;
        }

        /// <summary>
        /// Decimal subset of JavaScript <c>Number(string)</c>: surrounding
        /// whitespace, an optional sign, a decimal point and an exponent.
        /// Unlike JavaScript, hexadecimal, binary and octal prefixes are not
        /// accepted; Turnkey writes <c>exp</c> as decimal digits.
        /// </summary>
        private static bool TryParseJsNumber(string value, out double result)
        {
            return double.TryParse(
                value.Trim(),
                System.Globalization.NumberStyles.AllowLeadingSign
                    | System.Globalization.NumberStyles.AllowDecimalPoint
                    | System.Globalization.NumberStyles.AllowExponent,
                System.Globalization.CultureInfo.InvariantCulture,
                out result);
        }

        #endregion

        #region Private helpers

        /// <summary>
        /// Maximum accepted length, in characters, of an encrypted credential
        /// bundle. A genuine bundle is roughly 120 characters.
        /// </summary>
        private const int MaxCredentialBundleLength = 1024;

        /// <summary>
        /// Size, in bytes, that <see cref="Utf8JsonWriter"/> asks its
        /// <see cref="IBufferWriter{T}"/> for at minimum when it has to grow.
        /// </summary>
        private const int OtpPlaintextGrowthHint = 4096;

        /// <summary>
        /// UTF-8 decoder that throws on malformed byte sequences instead of
        /// silently substituting U+FFFD.
        /// </summary>
        private static readonly System.Text.UTF8Encoding StrictUtf8 =
            new System.Text.UTF8Encoding(
                encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

        /// <summary>
        /// Exceptions the HPKE catch blocks must let escape instead of
        /// relabelling as <see cref="InvalidOperationException"/>.
        /// </summary>
        /// <remarks>
        /// <para>
        /// <see cref="OutOfMemoryException"/> reports process-wide resource
        /// exhaustion. Reporting it as "hpkeDecrypt failed" hides the real
        /// fault and, on the bundle paths, an actual resource-exhaustion
        /// attempt.
        /// </para>
        /// <para>
        /// An <see cref="ArgumentException"/> escaping the HPKE primitives
        /// means malformed key material — bad hex, an out-of-range scalar, an
        /// invalid curve point — which is a caller error worth surfacing with
        /// its own type and message.
        /// </para>
        /// <para>
        /// <see cref="ArgumentNullException"/> is deliberately NOT passed
        /// through: the established contract for a missing required member of
        /// an HPKE parameters object is the wrapped upstream message, and
        /// callers assert on it.
        /// </para>
        /// </remarks>
        private static bool IsPassThrough(Exception error)
        {
            return error is OutOfMemoryException
                || (error is ArgumentException && !(error is ArgumentNullException));
        }

        /// <summary>
        /// Hex-string overload of <see cref="DeriveSS(byte[], byte[])"/>. Kept
        /// for the <see cref="HpkeDecrypt"/> path, whose receiver private key
        /// is supplied as hex by the caller.
        /// </summary>
        private static byte[] DeriveSS(byte[] encappedKeyBuf, string privHex)
        {
            return DeriveSS(encappedKeyBuf, Encoding.Uint8ArrayFromHexString(privHex));
        }

        private static byte[] DeriveSS(byte[] encappedKeyBuf, byte[] privBytes)
        {
            // Upstream noble p256.getSharedSecret validates the private scalar.
            var (d, domainParams) = ValidateAndDeserializeP256PrivateKey(privBytes);
            var privateKeyParams = new ECPrivateKeyParameters(d, domainParams);

            var point = domainParams.Curve.DecodePoint(encappedKeyBuf);
            var publicKeyParams = new ECPublicKeyParameters(point, domainParams);

            var agreement = new ECDHBasicAgreement();
            agreement.Init(privateKeyParams);
            var sharedSecretBig = agreement.CalculateAgreement(publicKeyParams);

            // Fixed-width left pad. The previous ToByteArrayUnsigned() +
            // conditional Array.Copy produced identical bytes but branched on
            // the number of leading zero bytes of the shared secret, i.e. on
            // secret data. AsUnsignedByteArray(32, ...) is unconditional.
            return Org.BouncyCastle.Utilities.BigIntegers.AsUnsignedByteArray(32, sharedSecretBig);
        }

        /// <summary>
        /// Validates a P-256 private key against noble's invariants: exactly
        /// 32 bytes and scalar in [1, n - 1]. Returns the parsed scalar and
        /// curve domain parameters for reuse.
        /// </summary>
        private static (BigInteger Scalar, ECDomainParameters DomainParams)
            ValidateAndDeserializeP256PrivateKey(byte[] privateKey)
        {
            if (privateKey == null)
            {
                throw new ArgumentNullException(nameof(privateKey));
            }
            if (privateKey.Length != 32)
            {
                throw new ArgumentException(
                    "invalid P-256 private key: expected 32 bytes, got " + privateKey.Length);
            }

            var curve = ECNamedCurveTable.GetByName(CryptoConstants.CURVE_NAME);
            var domainParams = new ECDomainParameters(curve.Curve, curve.G, curve.N, curve.H, curve.GetSeed());

            var d = new BigInteger(1, privateKey);
            if (d.SignValue == 0 || d.CompareTo(domainParams.N) >= 0)
            {
                throw new ArgumentException(
                    "invalid P-256 private key: scalar must be in [1, n - 1]");
            }
            return (d, domainParams);
        }

        private static byte[] GetKemContext(byte[] encappedKeyBuf, string publicKey)
        {
            return Encoding.ConcatUint8Arrays(
                encappedKeyBuf,
                Encoding.Uint8ArrayFromHexString(publicKey));
        }

        private static byte[] BuildLabeledIkm(byte[] label, byte[] ikm, byte[] suiteId)
        {
            return Encoding.ConcatUint8Arrays(Constants.HPKE_VERSION_BYTES, suiteId, label, ikm);
        }

        private static byte[] BuildLabeledInfo(byte[] label, byte[] info, byte[] suiteId, int len)
        {
            const int suiteIdStartIndex = 9;
            var ret = new byte[suiteIdStartIndex + suiteId.Length + label.Length + info.Length];

            ret[0] = 0;
            ret[1] = (byte)len;

            Array.Copy(Constants.HPKE_VERSION_BYTES, 0, ret, 2, Constants.HPKE_VERSION_BYTES.Length);
            Array.Copy(suiteId, 0, ret, suiteIdStartIndex, suiteId.Length);
            Array.Copy(label, 0, ret, suiteIdStartIndex + suiteId.Length, label.Length);
            Array.Copy(info, 0, ret, suiteIdStartIndex + suiteId.Length + label.Length, info.Length);

            return ret;
        }

        private static byte[] ExtractAndExpand(byte[] sharedSecret, byte[] ikm, byte[] info, int len)
        {
            var prk = Hkdf.Extract(sharedSecret, ikm);
            try
            {
                return Hkdf.Expand(prk, info, len);
            }
            finally
            {
                // prk is the HKDF pseudo-random key; every AES key and IV in
                // this suite derives from it.
                CryptographicOperations.ZeroMemory(prk);
            }
        }

        private static byte[] AesGcmDecrypt(byte[] encryptedData, byte[] key, byte[] iv, byte[] aad)
        {
            var cipher = new GcmBlockCipher(new AesEngine());
            cipher.Init(false, new AeadParameters(new KeyParameter(key), 128, iv, aad));

            var output = new byte[cipher.GetOutputSize(encryptedData.Length)];
            int len = cipher.ProcessBytes(encryptedData, 0, encryptedData.Length, output, 0);
            cipher.DoFinal(output, len);
            return output;
        }

        private static byte[] AesGcmEncrypt(byte[] plainData, byte[] key, byte[] iv, byte[] aad)
        {
            var cipher = new GcmBlockCipher(new AesEngine());
            cipher.Init(true, new AeadParameters(new KeyParameter(key), 128, iv, aad));

            var output = new byte[cipher.GetOutputSize(plainData.Length)];
            int len = cipher.ProcessBytes(plainData, 0, plainData.Length, output, 0);
            cipher.DoFinal(output, len);
            return output;
        }

        /// <summary>
        /// Strict, canonical-only base64url ("base64url without padding",
        /// RFC 4648 §5) decode.
        /// </summary>
        /// <remarks>
        /// A JWS signature segment is attacker-supplied, so every accepted
        /// spelling of one signature is a distinct wire form for the same
        /// verified token. The naive
        /// <c>Replace('-','+').Replace('_','/')</c> + <c>FromBase64String</c>
        /// decode admitted three families of alternate spellings:
        /// standard-base64 <c>+</c>/<c>/</c>, <c>=</c> padding and embedded
        /// whitespace (both silently tolerated by
        /// <see cref="Convert.FromBase64String"/>), and non-zero trailing bits
        /// in the final character (16 characters encode the same trailing
        /// 64th byte of a P-256 signature). All three are rejected here.
        /// </remarks>
        /// <exception cref="FormatException">
        /// The input is not canonical unpadded base64url.
        /// </exception>
        private static byte[] Base64UrlDecode(string input)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));

            // Alphabet check. Rejects '+', '/', '=', whitespace and anything
            // else Convert.FromBase64String would have silently accepted or
            // re-interpreted.
            for (int i = 0; i < input.Length; i++)
            {
                char c = input[i];
                bool inAlphabet =
                    (c >= 'A' && c <= 'Z')
                    || (c >= 'a' && c <= 'z')
                    || (c >= '0' && c <= '9')
                    || c == '-' || c == '_';
                if (!inAlphabet)
                {
                    throw new FormatException(
                        "invalid base64url: character at index " + i + " is outside the alphabet");
                }
            }

            // A trailing group of one character carries 6 bits and cannot
            // complete a byte, so no byte string encodes to length % 4 == 1.
            if (input.Length % 4 == 1)
            {
                throw new FormatException("invalid base64url: length " + input.Length + " is not decodable");
            }

            var padded = input.Replace('-', '+').Replace('_', '/');
            switch (padded.Length % 4)
            {
                case 2: padded += "=="; break;
                case 3: padded += "="; break;
            }
            var decoded = Convert.FromBase64String(padded);

            // Canonical form check: re-encoding the decoded bytes must
            // reproduce the input exactly. This is what rejects a final
            // character whose unused low bits are non-zero.
            var reencoded = Convert.ToBase64String(decoded)
                .TrimEnd('=')
                .Replace('+', '-')
                .Replace('/', '_');
            if (!string.Equals(reencoded, input, StringComparison.Ordinal))
            {
                throw new FormatException("invalid base64url: non-canonical encoding");
            }

            return decoded;
        }

        private static bool VerifyP256RawSignature(byte[] publicKeyBytes, byte[] signatureRaw, byte[] messageDigest)
        {
            // Upstream noble p256.verify accepts r||s of length 64. Anything
            // else is an invalid signature; return false.
            if (signatureRaw.Length != 64)
            {
                return false;
            }
            try
            {
                var curve = ECNamedCurveTable.GetByName(CryptoConstants.CURVE_NAME);
                var domainParams = new ECDomainParameters(curve.Curve, curve.G, curve.N, curve.H, curve.GetSeed());

                var point = curve.Curve.DecodePoint(publicKeyBytes);
                var publicKeyParams = new ECPublicKeyParameters(point, domainParams);

                var r = new BigInteger(1, signatureRaw, 0, 32);
                var s = new BigInteger(1, signatureRaw, 32, 32);
                byte[] derSignature = new DerSequence(new DerInteger(r), new DerInteger(s)).GetDerEncoded();

                var signer = SignerUtilities.GetSigner("NONEwithECDSA");
                signer.Init(false, publicKeyParams);
                signer.BlockUpdate(messageDigest, 0, messageDigest.Length);
                return signer.VerifySignature(derSignature);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Equivalent to upstream <c>turnkey.ts verifyEnclaveSignature</c>.
        /// Returns <c>true</c> when the signature verifies, <c>false</c>
        /// when the underlying ECDSA verify fails. Throws on mismatched
        /// signer key (matches upstream "expected signer key ... does not
        /// match signer key from bundle").
        /// </summary>
        private static bool VerifyEnclaveSignature(
            string? enclaveQuorumPublic,
            string? signatureHex,
            string? signedDataHex,
            string? dangerouslyOverrideSignerPublicKey)
        {
            string expectedSignerPublicKey =
                dangerouslyOverrideSignerPublicKey ?? Constants.PRODUCTION_SIGNER_SIGN_PUBLIC_KEY;

            // Rotation anchors apply ONLY when the caller supplied no explicit
            // override. An explicit override means "trust exactly this key", and
            // silently widening it to the rotation set would defeat that intent.
            bool anchorAccepted = string.Equals(
                enclaveQuorumPublic, expectedSignerPublicKey, StringComparison.Ordinal);

            if (!anchorAccepted && dangerouslyOverrideSignerPublicKey == null)
            {
                var rotationKeys = Constants.ROTATION_SIGNER_SIGN_PUBLIC_KEYS;
                for (int i = 0; i < rotationKeys.Count; i++)
                {
                    if (string.Equals(enclaveQuorumPublic, rotationKeys[i], StringComparison.Ordinal))
                    {
                        // Verify against the matched anchor, not the pin.
                        expectedSignerPublicKey = rotationKeys[i];
                        anchorAccepted = true;
                        break;
                    }
                }
            }

            if (!anchorAccepted)
            {
                throw new InvalidOperationException(
                    "expected signer key " + expectedSignerPublicKey
                    + " does not match signer key from bundle: " + enclaveQuorumPublic);
            }

            // Upstream returns false when the verify call fails; the caller
            // composes the contextual error message.
            if (string.IsNullOrEmpty(signatureHex) || string.IsNullOrEmpty(signedDataHex))
            {
                return false;
            }

            try
            {
                var publicKeyBytes = Encoding.Uint8ArrayFromHexString(expectedSignerPublicKey);
                var signatureBytes = Encoding.Uint8ArrayFromHexString(signatureHex!);
                var messageBytes = Encoding.Uint8ArrayFromHexString(signedDataHex!);

                var curve = ECNamedCurveTable.GetByName(CryptoConstants.CURVE_NAME);
                var domainParams = new ECDomainParameters(curve.Curve, curve.G, curve.N, curve.H, curve.GetSeed());
                var point = curve.Curve.DecodePoint(publicKeyBytes);
                var publicKeyParams = new ECPublicKeyParameters(point, domainParams);

                var signer = SignerUtilities.GetSigner("SHA-256withECDSA");
                signer.Init(false, publicKeyParams);
                signer.BlockUpdate(messageBytes, 0, messageBytes.Length);

                return signer.VerifySignature(signatureBytes);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Equivalent to upstream <c>turnkey.ts decodeKey</c>. Default and
        /// unknown <paramref name="keyFormat"/> values fall back to hex
        /// parsing exactly like upstream <c>default:</c> branch, and report the
        /// fallback through <see cref="Diagnostics.OnWarning"/>.
        /// </summary>
        private static byte[] DecodeKey(string privateKey, string? keyFormat)
        {
            if (!string.Equals(keyFormat, "SOLANA", StringComparison.Ordinal)
                && !string.Equals(keyFormat, "HEXADECIMAL", StringComparison.Ordinal))
            {
                // Upstream turnkey.ts:299-302 default: branch —
                //   console.warn(`invalid key format: ${keyFormat}. Defaulting to HEXADECIMAL.`)
                // A silently misinterpreted key format is how a caller ends up
                // importing the wrong bytes, so the fallback has to be
                // observable. `undefined` (not `null`) keeps the rendered text
                // identical to the upstream template literal for an omitted
                // keyFormat.
                Diagnostics.Warn(
                    "invalid key format: " + (keyFormat ?? "undefined") + ". Defaulting to HEXADECIMAL.");
            }

            if (string.Equals(keyFormat, "SOLANA", StringComparison.Ordinal))
            {
                var decoded = Encoding.Base58Decode(privateKey);
                if (decoded.Length != 64)
                {
                    throw new InvalidOperationException(
                        "invalid key length. Expected 64 bytes. Got " + decoded.Length + ".");
                }
                var first32 = new byte[32];
                Array.Copy(decoded, 0, first32, 0, 32);
                return first32;
            }
            // HEXADECIMAL (and unknown fallback). Upstream "default:" branch
            // also accepts the unknown case by falling through to hex parsing.
            string normalized = privateKey.StartsWith("0x", StringComparison.Ordinal)
                ? privateKey.Substring(2)
                : privateKey;
            return Encoding.Uint8ArrayFromHexString(normalized);
        }

        private static string? GetStringOrNull(JsonElement element, string propertyName)
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            if (!element.TryGetProperty(propertyName, out var value))
            {
                return null;
            }
            if (value.ValueKind == JsonValueKind.Null || value.ValueKind == JsonValueKind.Undefined)
            {
                return null;
            }
            return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }

        #endregion
    }
}

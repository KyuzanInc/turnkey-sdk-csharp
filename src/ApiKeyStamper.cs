// Logical compatibility port of @turnkey/api-key-stamper@0.5.0
//
// Upstream snapshot:
//   tests/UpstreamSources/turnkey-api-key-stamper-0.5.0/
//
// Files covered:
//   ts-source/index.ts                -> ApiKeyStamper class + signWithApiKey
//                                         + stampHeaderName constant
//   ts-source/purejs.ts               -> signWithApiKey "purejs" runtime
//                                         (P-256 ECDSA via @noble/curves,
//                                          SHA-256, DER hex output)
//
// Runtime selection note:
//   The upstream package supports three runtimes — "browser" (WebCrypto),
//   "node" (Node crypto), "purejs" (@noble/curves). This C# port mirrors
//   the **purejs** runtime since BouncyCastle exposes the same primitives
//   in a single backend. There is no runtime detection in C#; behavior is
//   identical to what upstream produces when `runtimeOverride = "purejs"`
//   is passed.
//
// Wire behavior:
//   - DER encoding matches the format consumed by the Turnkey API.
//   - The stamp JSON shape is exactly the upstream's
//     { publicKey, scheme, signature } in this order.
//   - The X-Stamp header value is base64url(JSON), matching upstream's
//     `stringToBase64urlString(JSON.stringify(stamp))`.
//   - SHA-256(content) and deterministic ECDSA (RFC 6979) are used.
//   - C# explicitly normalizes to low-S. The pinned upstream PureJS fixture
//     emits the equivalent high-S form for the retained vector, so signature
//     byte identity is not claimed; r and s ↔ (n - s) are verified in tests.
//
// Raw signature format, ported from @turnkey/api-key-stamper@0.6.21
// (supplementary pin, see docs/adr/0006-supplementary-feature-pins.md):
//
// Upstream snapshot:
//   tests/UpstreamSources/turnkey-api-key-stamper-0.6.21/
//
// Files covered:
//   ts-source/index.ts (subset)       -> SignatureFormat enum /
//                                         ApiKeyStamper.Sign(payload, format)
//   Upstream Raw is fromDerSignature(signWithApiKey(...)): the same signature
//   as the DER form, written as 32-byte r || 32-byte s hex. This port builds
//   the raw bytes from (r, s) directly instead of re-parsing its own DER.

using System;
using System.IO;
using System.Security.Cryptography;
using Org.BouncyCastle.Asn1.X9;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Security;

namespace Turnkey
{
    /// <summary>
    /// Output encoding of <see cref="ApiKeyStamper.Sign(string, SignatureFormat)"/>.
    /// Mirrors upstream <c>SignatureFormat</c> in
    /// <c>@turnkey/api-key-stamper@0.6.21</c>.
    /// </summary>
    public enum SignatureFormat
    {
        /// <summary>ASN.1 DER <c>SEQUENCE { r INTEGER, s INTEGER }</c>, hex encoded.</summary>
        Der,

        /// <summary>
        /// 64 bytes, 32-byte big-endian <c>r</c> followed by 32-byte
        /// big-endian <c>s</c>, hex encoded (128 characters).
        /// </summary>
        Raw,
    }

    /// <summary>
    /// Stamper for Turnkey API requests. Logical compatibility port of
    /// <c>@turnkey/api-key-stamper</c> version 0.5.0, plus the raw signature
    /// format of version 0.6.21.
    /// </summary>
    /// <remarks>
    /// <para><b>Runtime parity target:</b> this port mirrors upstream's
    /// <c>purejs</c> runtime (deterministic ECDSA via RFC 6979), with an
    /// intentional canonical low-S normalization in this implementation.
    /// Upstream's default <c>detectRuntime()</c> picks <c>"node"</c> in
    /// Node which dispatches to <c>nodecrypto.ts</c> and produces
    /// non-deterministic signatures (random k); behavior parity with
    /// that runtime is intentionally NOT a goal — Turnkey's backend
    /// accepts either, but the C# wire bytes will only match
    /// deterministically against upstream <c>runtimeOverride: "purejs"</c>
    /// callers. All three runtimes produce signatures that verify against
    /// the same public key, so end-to-end Turnkey API calls work
    /// regardless.</para>
    /// <para><b>Validation timing:</b> the constructor parses but does NOT
    /// validate the private key. Validation happens in
    /// <see cref="SignWithApiKey(string)"/>, matching upstream which only
    /// constructs noble's key object at sign time.</para>
    /// </remarks>
    public class ApiKeyStamper
    {
        /// <summary>Header name used by Turnkey API requests.</summary>
        public const string StampHeaderName = "X-Stamp";

        /// <summary>Turnkey signature scheme identifier for P-256 API keys.</summary>
        public const string SignatureScheme = "SIGNATURE_SCHEME_TK_API_P256";

        private readonly string _apiPublicKey;
        private readonly string _apiPrivateKey;

        /// <summary>
        /// Initialize the stamper with a P-256 API key pair.
        /// </summary>
        /// <param name="apiPublicKey">Compressed P-256 public key as hex (66 chars).</param>
        /// <param name="apiPrivateKey">P-256 private key scalar as 64 hex chars.</param>
        /// <remarks>
        /// The constructor only stores the strings. Key parsing and range
        /// validation happen lazily in <see cref="SignWithApiKey(string)"/>,
        /// matching upstream which builds noble's key object on each sign.
        /// </remarks>
        public ApiKeyStamper(string apiPublicKey, string apiPrivateKey)
        {
            // Upstream constructor only assigns config fields without
            // validating; mirror that exactly. We do allow null here so a
            // subsequent SignWithApiKey call surfaces the failure naturally.
            _apiPublicKey = apiPublicKey!;
            _apiPrivateKey = apiPrivateKey!;
        }

        /// <summary>
        /// Output of <see cref="Stamp(string)"/>: the header name and the
        /// base64url-encoded stamp JSON to use as the header value.
        /// </summary>
        public class StampResult
        {
            public string StampHeaderName { get; set; } = string.Empty;
            public string StampHeaderValue { get; set; } = string.Empty;
        }

        /// <summary>
        /// Internal JSON shape of the stamp. Field order matches upstream
        /// (<c>publicKey, scheme, signature</c>) so the base64url-encoded
        /// header value is wire-identical to what
        /// <c>JSON.stringify({ publicKey, scheme, signature })</c> produces.
        /// </summary>
        public class TurnkeyStamp
        {
            [System.Text.Json.Serialization.JsonPropertyName("publicKey")]
            public string PublicKey { get; set; } = string.Empty;

            [System.Text.Json.Serialization.JsonPropertyName("scheme")]
            public string Scheme { get; set; } = string.Empty;

            [System.Text.Json.Serialization.JsonPropertyName("signature")]
            public string Signature { get; set; } = string.Empty;
        }

        /// <summary>
        /// Produce a Turnkey API stamp for <paramref name="payload"/>.
        /// Equivalent to upstream <c>ApiKeyStamper.stamp(payload)</c>.
        /// </summary>
        public StampResult Stamp(string payload)
        {
            if (payload == null) throw new ArgumentNullException(nameof(payload));

            string signatureDerHex = SignWithApiKey(payload, out string canonicalPublicKey);

            var stamp = new TurnkeyStamp
            {
                // The CANONICAL lower-case public key derived from the private
                // key, not the caller's spelling of _apiPublicKey. Since the
                // comparison below accepts either hex spelling, an upper-case
                // configuration would otherwise put an unusual spelling on the
                // wire; Turnkey issues these keys in canonical lower-case hex,
                // so the derived form is the one the backend is known to expect.
                // For any lower-case configuration this is byte-identical to
                // _apiPublicKey, because validation has already proved the two
                // decode to the same bytes.
                PublicKey = canonicalPublicKey,
                Scheme = SignatureScheme,
                Signature = signatureDerHex,
            };

            string stampJson = System.Text.Json.JsonSerializer.Serialize(
                stamp, typeof(TurnkeyStamp), TurnkeyJsonContext.JsCompatibleOptions);

            return new StampResult
            {
                StampHeaderName = StampHeaderName,
                StampHeaderValue = Encoding.StringToBase64UrlString(stampJson),
            };
        }

        /// <summary>
        /// Mirror of upstream <c>purejs.ts signWithApiKey</c>. Verifies that
        /// the configured public key matches the one derived from the
        /// configured private key, then SHA-256-hashes the payload and signs
        /// it with deterministic ECDSA (RFC 6979), normalizes the signature
        /// to low-S, and returns DER-encoded hexadecimal.
        /// </summary>
        public string SignWithApiKey(string content)
        {
            return SignWithApiKey(content, out _);
        }

        /// <summary>
        /// Sign <paramref name="payload"/> with the API key and return the
        /// signature in <paramref name="format"/>. Equivalent to upstream
        /// <c>ApiKeyStamper.sign(payload, format)</c> in
        /// <c>@turnkey/api-key-stamper@0.6.21</c>.
        /// </summary>
        /// <remarks>
        /// Both formats carry the same low-S signature over
        /// <c>SHA-256(UTF-8 payload)</c> that <see cref="SignWithApiKey(string)"/>
        /// produces. <see cref="SignatureFormat.Raw"/> is the form Turnkey
        /// expects in a client signature, for example the login message of
        /// the email OTP flow.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="payload"/> is null.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="format"/> is not a defined value.</exception>
        public string Sign(string payload, SignatureFormat format)
        {
            if (payload == null) throw new ArgumentNullException(nameof(payload));

            switch (format)
            {
                case SignatureFormat.Raw:
                {
                    BigInteger[] rs = SignRS(payload, out _);
                    var raw = new byte[64];
                    Org.BouncyCastle.Utilities.BigIntegers.AsUnsignedByteArray(rs[0], raw, 0, 32);
                    Org.BouncyCastle.Utilities.BigIntegers.AsUnsignedByteArray(rs[1], raw, 32, 32);
                    return Encoding.Uint8ArrayToHexString(raw);
                }
                case SignatureFormat.Der:
                    return SignWithApiKey(payload, out _);
                default:
                    throw new ArgumentOutOfRangeException(
                        nameof(format), "Unsupported signature format: " + format);
            }
        }

        /// <summary>
        /// Core of <see cref="SignWithApiKey(string)"/>, additionally handing
        /// back the canonical lower-case hex of the public key derived from the
        /// configured private key so <see cref="Stamp(string)"/> can embed that
        /// rather than the caller's spelling. Kept as one method so the key is
        /// derived — and the decoded private key zeroed — exactly once per call.
        /// </summary>
        private string SignWithApiKey(string content, out string canonicalPublicKey)
        {
            BigInteger[] rs = SignRS(content, out canonicalPublicKey);
            return EncodeDerSignatureHex(rs[0], rs[1]);
        }

        /// <summary>
        /// Validates the configured key pair and returns the low-S
        /// <c>(r, s)</c> of a deterministic ECDSA signature over
        /// <c>SHA-256(content)</c>. Shared by every output format.
        /// </summary>
        private BigInteger[] SignRS(string content, out string canonicalPublicKey)
        {
            if (content == null) throw new ArgumentNullException(nameof(content));

            // Decoded ONCE per call and zeroed in the finally below. The
            // previous shape decoded _apiPrivateKey twice (once inside the
            // Crypto.GetPublicKey(string) overload, once again for the signing
            // scalar) and left both buffers for the GC, so an Http instance —
            // which holds its stamper for its whole lifetime — accumulated two
            // uncleared byte[32] copies of the API private key per signed
            // request.
            //
            // Ordering note: the hex decode has to stay ahead of the public-key
            // validation because the GetPublicKey(string) overload it replaces
            // decoded first too. Invalid hex therefore still surfaces as
            // ArgumentException from Uint8ArrayFromHexString, and a
            // well-formed-but-out-of-range scalar still surfaces from
            // GetPublicKey, in exactly the original order.
            byte[] privateKeyBytes = Encoding.Uint8ArrayFromHexString(_apiPrivateKey);
            try
            {
                // Upstream `purejs.ts`:
                //   const publicKey = p256.getPublicKey(input.privateKey, true);
                //   const publicKeyString = uint8ArrayToHexString(publicKey);
                //   if (publicKeyString != input.publicKey) throw new Error(...);
                //
                // Crypto.GetPublicKey enforces the noble invariants (exact
                // 32-byte private key, scalar in [1, n - 1]) before deriving the
                // public key. Per the upstream pattern this validation happens
                // at sign time, not at constructor time.
                byte[] derivedPublicKeyBytes = Crypto.GetPublicKey(privateKeyBytes, isCompressed: true);
                string derivedPublicKey = Encoding.Uint8ArrayToHexString(derivedPublicKeyBytes);
                if (!ConfiguredPublicKeyMatches(derivedPublicKeyBytes))
                {
                    throw new InvalidOperationException(
                        "Bad API key. Expected to get public key " + _apiPublicKey
                        + ", got " + derivedPublicKey);
                }

                canonicalPublicKey = derivedPublicKey;

                // Upstream:
                //   const hash = createHash().update(input.content).digest();   // SHA-256
                //   const signature = p256.sign(hash, input.privateKey);        // RFC 6979
                //   return signature.toDERHex();
                var curve = ECNamedCurveTable.GetByName(CryptoConstants.CURVE_NAME);
                var domainParams = new ECDomainParameters(curve.Curve, curve.G, curve.N, curve.H, curve.GetSeed());
                var privateKeyScalar = new BigInteger(1, privateKeyBytes);

                byte[] payloadBytes = System.Text.Encoding.UTF8.GetBytes(content);

                var digest = DigestUtilities.GetDigest("SHA-256");
                digest.BlockUpdate(payloadBytes, 0, payloadBytes.Length);
                var hash = new byte[digest.GetDigestSize()];
                digest.DoFinal(hash, 0);

                var hmacCalculator = new HMacDsaKCalculator(DigestUtilities.GetDigest("SHA-256"));
                var signer = new ECDsaSigner(hmacCalculator);
                signer.Init(true, new ECPrivateKeyParameters(privateKeyScalar, domainParams));

                BigInteger[] signature = signer.GenerateSignature(hash);
                BigInteger r = signature[0];
                BigInteger s = signature[1];

                // Intentional low-S normalization. The pinned upstream PureJS
                // fixture emits the mathematically equivalent high-S form for the
                // retained vector. The C# contract selects the canonical form
                // s <= n/2; compatibility tests assert identical r and
                // s_csharp = n - s_upstream when the upstream value is high-S.
                BigInteger halfN = domainParams.N.ShiftRight(1);
                if (s.CompareTo(halfN) > 0)
                {
                    s = domainParams.N.Subtract(s);
                }

                return new[] { r, s };
            }
            finally
            {
                CryptographicOperations.ZeroMemory(privateKeyBytes);
            }
        }

        /// <summary>
        /// Compares the public key derived from the configured private key
        /// against the configured public key, by decoded BYTES rather than by
        /// hex spelling.
        /// </summary>
        /// <remarks>
        /// An ordinal string comparison rejected a perfectly valid keypair whose
        /// configured public key happened to be spelled in upper-case hex, and
        /// the resulting "expected X, got Y" message showed two values that look
        /// identical to a reader. Comparing bytes accepts either spelling.
        /// <para>A configured key that is null, empty or not valid hex cannot be
        /// decoded and is reported as a mismatch — the same
        /// <see cref="InvalidOperationException"/> the ordinal comparison used to
        /// produce, rather than an <see cref="ArgumentException"/> escaping from
        /// the hex decoder.</para>
        /// </remarks>
        private bool ConfiguredPublicKeyMatches(byte[] derivedPublicKeyBytes)
        {
            byte[] configuredPublicKeyBytes;
            try
            {
                configuredPublicKeyBytes = Encoding.Uint8ArrayFromHexString(_apiPublicKey);
            }
            catch (ArgumentException)
            {
                return false;
            }

            return derivedPublicKeyBytes.AsSpan().SequenceEqual(configuredPublicKeyBytes.AsSpan());
        }

        /// <summary>
        /// Encode the <c>(r, s)</c> pair as a DER ASN.1 SEQUENCE of two
        /// INTEGERs, then hex-encode the result.
        /// Uses the same DER SEQUENCE-of-INTEGERs representation as noble's
        /// <c>signature.toDERHex()</c>.
        /// </summary>
        private static string EncodeDerSignatureHex(BigInteger r, BigInteger s)
        {
            byte[] rBytes = r.ToByteArrayUnsigned();
            byte[] sBytes = s.ToByteArrayUnsigned();

            bool rNeedsPadding = rBytes.Length > 0 && (rBytes[0] & 0x80) != 0;
            bool sNeedsPadding = sBytes.Length > 0 && (sBytes[0] & 0x80) != 0;
            int rLen = rBytes.Length + (rNeedsPadding ? 1 : 0);
            int sLen = sBytes.Length + (sNeedsPadding ? 1 : 0);

            int contentLen = 2 + rLen + 2 + sLen; // (INTEGER tag + length) * 2 + r + s

            using (var ms = new MemoryStream())
            {
                ms.WriteByte(0x30); // SEQUENCE

                if (contentLen >= 128)
                {
                    // Long-form length (1 octet count). For ECDSA P-256
                    // signatures the total length never exceeds 0x7f in
                    // practice; this branch is defensive.
                    ms.WriteByte(0x81);
                    ms.WriteByte((byte)contentLen);
                }
                else
                {
                    ms.WriteByte((byte)contentLen);
                }

                ms.WriteByte(0x02); // INTEGER tag (r)
                ms.WriteByte((byte)rLen);
                if (rNeedsPadding) ms.WriteByte(0x00);
                ms.Write(rBytes, 0, rBytes.Length);

                ms.WriteByte(0x02); // INTEGER tag (s)
                ms.WriteByte((byte)sLen);
                if (sNeedsPadding) ms.WriteByte(0x00);
                ms.Write(sBytes, 0, sBytes.Length);

                return Encoding.Uint8ArrayToHexString(ms.ToArray());
            }
        }
    }
}

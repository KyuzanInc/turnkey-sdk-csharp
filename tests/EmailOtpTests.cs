// EmailOtpTests.cs — xunit tests for the email OTP helpers in src/Crypto.cs
// (Crypto.EncryptOtpCodeToBundle, Crypto.VerifyOtpVerificationToken).
//
// Vector sources:
//   tests/UpstreamSources/turnkey-crypto-2.15.0/ts-source/__tests__/crypto-test.ts
//     "OTP Verification Token" block: the production-signed token, the
//     deterministic test private key, and the claim set.
//
// The production TLS fetcher private key is Turnkey's, so a valid OTP target
// bundle or an unexpired token can only be produced here with a test key and
// the dangerouslyOverrideSignerPublicKey argument. The production key itself
// is exercised by the retained production-signed token: it verifies with the
// default key and is rejected only for its expiry.

using System;
using System.Text.Json;
using FluentAssertions;
using Org.BouncyCastle.Asn1.X9;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Security;
using Xunit;

namespace Turnkey.Tests
{
    public class EmailOtpTests
    {
        // ============================================================
        // Upstream vectors (crypto-test.ts, "OTP Verification Token")
        // ============================================================

        // Real enclave-issued token, signed with the production TLS fetcher key.
        // exp is 1782919651261 ms (2026-07-01), so it is permanently expired.
        private const string ProductionSignedToken =
            "eyJ0eXAiOiJKV1QiLCJhbGciOiJFUzI1NiJ9."
            + "eyJleHAiOiIxNzgyOTE5NjUxMjYxIiwiaWQiOiJlYjM5YjE5OS0zMzUyLTQyODktYjMxZi01NzE5NGM3OTYwOWMiLCJvcmdhbml6YXRpb25faWQiOiI3ZmYxODlmYi1kZjdkLTQ1MmUtODU0MC01NzYzMmUzODBiNzciLCJ2ZXJpZmljYXRpb25fdHlwZSI6Ik9UUF9UWVBFX0VNQUlMIiwiY29udGFjdCI6InVzZXJAZXhhbXBsZS5jb20iLCJwdWJsaWNfa2V5IjoiMDM2MzM1Yjc4ZjkyNzM2ZTMyZTk5ZGM2YWVkOTc5YWZmMGI1YzI0MTkyZTc2YjE2MjhhYTU0ZWRhZjU4YzhjMTVkIn0."
            + "YMtLA5vVUTiYhW5CIitrGXb-fk4MWx-MNVC4etopkKVro6tn0CP-Uz7biSZOunASsEc3jkjJWnFIn2AMpuZomg";

        // Upstream deterministic test signer.
        private const string TestPrivateKeyHex =
            "7b2e9c5f4a1d8036e9b0c2a4f6d8e0f123456789abcdef0123456789abcdef01";

        private static readonly string TestPublicKeyHex = Encoding.Uint8ArrayToHexString(
            Crypto.GetPublicKey(TestPrivateKeyHex, isCompressed: true));

        // Upstream fullClaims, in upstream key order.
        private const string FullClaimsJson =
            "{\"id\":\"test-id\",\"verification_type\":\"OTP_TYPE_EMAIL\",\"contact\":\"user@example.com\","
            + "\"organization_id\":\"test-org\",\"public_key\":\"deadbeef\",\"exp\":\"9999999999999\"}";

        private const string Es256Header = "{\"typ\":\"JWT\",\"alg\":\"ES256\"}";

        // ============================================================
        // VerifyOtpVerificationToken — upstream tests
        // ============================================================

        /// upstream: tests/UpstreamSources/turnkey-crypto-2.15.0/ts-source/__tests__/crypto-test.ts:493 "OTP Verification Token: verifies and decodes a valid OTP verification token JWT"
        [Fact]
        public void VerifyOtpVerificationToken_ValidTestSignedToken_ReturnsClaims()
        {
            string jwt = SignTestToken(Es256Header, FullClaimsJson);

            var claims = Crypto.VerifyOtpVerificationToken(jwt, TestPublicKeyHex);

            claims.Id.Should().Be("test-id");
            claims.VerificationType.Should().Be("OTP_TYPE_EMAIL");
            claims.Contact.Should().Be("user@example.com");
            claims.OrganizationId.Should().Be("test-org");
            claims.PublicKey.Should().Be("deadbeef");
            claims.Exp.Should().Be("9999999999999");
            claims.PayloadJson.Should().Be(FullClaimsJson);
        }

        /// upstream: tests/UpstreamSources/turnkey-crypto-2.15.0/ts-source/__tests__/crypto-test.ts:507 "OTP Verification Token: throws error for invalid JWT format"
        [Fact]
        public void VerifyOtpVerificationToken_TwoSegments_Throws()
        {
            Action act = () => Crypto.VerifyOtpVerificationToken("invalid.jwt");
            act.Should().Throw<InvalidOperationException>().WithMessage("invalid JWT: need 3 parts");
        }

        /// upstream: tests/UpstreamSources/turnkey-crypto-2.15.0/ts-source/__tests__/crypto-test.ts:513 "OTP Verification Token: throws for an invalid signature"
        [Fact]
        public void VerifyOtpVerificationToken_TamperedProductionSignature_Throws()
        {
            var parts = ProductionSignedToken.Split('.');
            string sig = parts[2];
            string tampered = parts[0] + "." + parts[1] + "." + (sig[0] == 'A' ? "B" : "A") + sig.Substring(1);

            Action act = () => Crypto.VerifyOtpVerificationToken(tampered);
            act.Should().Throw<InvalidOperationException>().WithMessage("*signature is invalid*");
        }

        /// upstream: tests/UpstreamSources/turnkey-crypto-2.15.0/ts-source/__tests__/crypto-test.ts:522 "OTP Verification Token: throws for a validly-signed token missing a required claim"
        [Fact]
        public void VerifyOtpVerificationToken_MissingContactClaim_Throws()
        {
            string jwt = SignTestToken(Es256Header,
                "{\"id\":\"test-id\",\"verification_type\":\"OTP_TYPE_EMAIL\","
                + "\"organization_id\":\"test-org\",\"public_key\":\"deadbeef\",\"exp\":\"9999999999999\"}");

            Action act = () => Crypto.VerifyOtpVerificationToken(jwt, TestPublicKeyHex);
            act.Should().Throw<InvalidOperationException>().WithMessage("*missing required 'contact' claim*");
        }

        /// upstream: tests/UpstreamSources/turnkey-crypto-2.15.0/ts-source/__tests__/crypto-test.ts:533 "OTP Verification Token: rejects a token signed by a different key than the override"
        [Fact]
        public void VerifyOtpVerificationToken_TestSignedToken_RejectedByProductionKey()
        {
            string jwt = SignTestToken(Es256Header, FullClaimsJson);

            Action act = () => Crypto.VerifyOtpVerificationToken(jwt);
            act.Should().Throw<InvalidOperationException>().WithMessage("*signature is invalid*");
        }

        /// upstream: tests/UpstreamSources/turnkey-crypto-2.15.0/ts-source/__tests__/crypto-test.ts:541 "OTP Verification Token: throws for an expired token"
        [Fact]
        public void VerifyOtpVerificationToken_ProductionSignedToken_IsRejectedAsExpired()
        {
            // Reaching the expiry error, not "signature is invalid", proves the
            // pinned production TLS fetcher key verified the signature first.
            Action act = () => Crypto.VerifyOtpVerificationToken(ProductionSignedToken);
            act.Should().Throw<InvalidOperationException>().WithMessage("*has expired*");
        }

        /// upstream: tests/UpstreamSources/turnkey-crypto-2.15.0/ts-source/__tests__/crypto-test.ts:550 "OTP Verification Token: throws for a validly-signed but expired token"
        [Fact]
        public void VerifyOtpVerificationToken_ExpiredTestSignedToken_Throws()
        {
            string jwt = SignTestToken(Es256Header, FullClaimsJson.Replace("9999999999999", "1000000000000"));

            Action act = () => Crypto.VerifyOtpVerificationToken(jwt, TestPublicKeyHex);
            act.Should().Throw<InvalidOperationException>().WithMessage("*has expired*");
        }

        /// upstream: tests/UpstreamSources/turnkey-crypto-2.15.0/ts-source/__tests__/crypto-test.ts:558 "OTP Verification Token: throws for a non-numeric exp claim"
        [Fact]
        public void VerifyOtpVerificationToken_NonNumericExp_Throws()
        {
            string jwt = SignTestToken(Es256Header, FullClaimsJson.Replace("9999999999999", "notanumber"));

            Action act = () => Crypto.VerifyOtpVerificationToken(jwt, TestPublicKeyHex);
            act.Should().Throw<InvalidOperationException>().WithMessage("*invalid 'exp' claim*");
        }

        /// upstream: tests/UpstreamSources/turnkey-crypto-2.15.0/ts-source/__tests__/crypto-test.ts:565 "OTP Verification Token: throws for a non-ES256 alg header"
        [Fact]
        public void VerifyOtpVerificationToken_Hs256Header_ThrowsBeforeSignatureCheck()
        {
            string jwt = B64Url("{\"typ\":\"JWT\",\"alg\":\"HS256\"}") + "." + B64Url(FullClaimsJson) + ".AAAA";

            Action act = () => Crypto.VerifyOtpVerificationToken(jwt);
            act.Should().Throw<InvalidOperationException>().WithMessage("*unsupported alg*");
        }

        // ============================================================
        // VerifyOtpVerificationToken — C# additions
        // ============================================================

        [Fact]
        public void VerifyOtpVerificationToken_ProductionSignedToken_VerifiesWithoutExpiryCheck()
        {
            // Pins PRODUCTION_TLS_FETCHER_SIGN_PUBLIC_KEY to a real Turnkey token.
            var claims = Crypto.VerifyOtpVerificationToken(ProductionSignedToken, checkExpiry: false);

            claims.Id.Should().Be("eb39b199-3352-4289-b31f-57194c79609c");
            claims.VerificationType.Should().Be("OTP_TYPE_EMAIL");
            claims.Contact.Should().Be("user@example.com");
            claims.OrganizationId.Should().Be("7ff189fb-df7d-452e-8540-57632e380b77");
            claims.PublicKey.Should().Be("036335b78f92736e32e99dc6aed979aff0b5c24192e76b1628aa54edaf58c8c15d");
            claims.Exp.Should().Be("1782919651261");
        }

        [Fact]
        public void VerifyOtpVerificationToken_ExpiredToken_AcceptedWhenExpiryCheckIsOff()
        {
            string jwt = SignTestToken(Es256Header, FullClaimsJson.Replace("9999999999999", "1000000000000"));

            var claims = Crypto.VerifyOtpVerificationToken(jwt, checkExpiry: false, TestPublicKeyHex);

            claims.Exp.Should().Be("1000000000000");
        }

        [Fact]
        public void VerifyOtpVerificationToken_NonNumericExp_StillRejectedWhenExpiryCheckIsOff()
        {
            string jwt = SignTestToken(Es256Header, FullClaimsJson.Replace("9999999999999", "notanumber"));

            Action act = () => Crypto.VerifyOtpVerificationToken(jwt, checkExpiry: false, TestPublicKeyHex);
            act.Should().Throw<InvalidOperationException>().WithMessage("*invalid 'exp' claim*");
        }

        [Fact]
        public void VerifyOtpVerificationToken_EditedPayload_IsRejected()
        {
            // Swap the payload for one naming another email, keeping the
            // original signature: the edit must not verify.
            string jwt = SignTestToken(Es256Header, FullClaimsJson);
            var parts = jwt.Split('.');
            string edited = parts[0] + "."
                + B64Url(FullClaimsJson.Replace("user@example.com", "attacker@example.com"))
                + "." + parts[2];

            Action act = () => Crypto.VerifyOtpVerificationToken(edited, checkExpiry: false, TestPublicKeyHex);
            act.Should().Throw<InvalidOperationException>().WithMessage("*signature is invalid*");
        }

        [Fact]
        public void VerifyOtpVerificationToken_ReturnsSignedContactAndKey_ForTheCallerToCompare()
        {
            // The helper does not know the expected email or session key; a
            // token issued for another account comes back with that account's
            // claims, and the login flow must refuse it.
            string otherAccount = FullClaimsJson
                .Replace("user@example.com", "someone-else@example.com")
                .Replace("deadbeef", "02aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
            string jwt = SignTestToken(Es256Header, otherAccount);

            var claims = Crypto.VerifyOtpVerificationToken(jwt, TestPublicKeyHex);

            claims.Contact.Should().Be("someone-else@example.com").And.NotBe("user@example.com");
            claims.PublicKey.Should().NotBe("deadbeef");
        }

        [Fact]
        public void VerifyOtpVerificationToken_Base64UrlPayloadWithDashAndUnderscore_Verifies()
        {
            // Plain base64 decoding drops '-' and '_'. These claim values are
            // chosen so the payload segment contains both.
            string payload = FullClaimsJson.Replace("test-id", "id>>>???~~~");
            string payloadB64 = B64Url(payload);
            payloadB64.Should().Contain("-").And.Contain("_");

            string jwt = SignTestToken(Es256Header, payload);
            var claims = Crypto.VerifyOtpVerificationToken(jwt, TestPublicKeyHex);

            claims.Id.Should().Be("id>>>???~~~");
        }

        [Fact]
        public void VerifyOtpVerificationToken_WrongTyp_Throws()
        {
            string jwt = SignTestToken("{\"typ\":\"at+jwt\",\"alg\":\"ES256\"}", FullClaimsJson);

            Action act = () => Crypto.VerifyOtpVerificationToken(jwt, TestPublicKeyHex);
            act.Should().Throw<InvalidOperationException>().WithMessage("*unsupported typ*");
        }

        [Fact]
        public void VerifyOtpVerificationToken_MissingAlg_Throws()
        {
            string jwt = SignTestToken("{\"typ\":\"JWT\"}", FullClaimsJson);

            Action act = () => Crypto.VerifyOtpVerificationToken(jwt, TestPublicKeyHex);
            act.Should().Throw<InvalidOperationException>()
               .WithMessage("OTP verification token has unsupported alg (expected 'ES256'): undefined");
        }

        [Theory]
        [InlineData("a.b.c.d")]
        [InlineData("abc")]
        public void VerifyOtpVerificationToken_WrongSegmentCount_Throws(string jwt)
        {
            Action act = () => Crypto.VerifyOtpVerificationToken(jwt);
            act.Should().Throw<InvalidOperationException>().WithMessage("invalid JWT: need 3 parts");
        }

        [Fact]
        public void VerifyOtpVerificationToken_EmptyRequiredClaim_Throws()
        {
            string jwt = SignTestToken(Es256Header, FullClaimsJson.Replace("\"test-org\"", "\"\""));

            Action act = () => Crypto.VerifyOtpVerificationToken(jwt, TestPublicKeyHex);
            act.Should().Throw<InvalidOperationException>().WithMessage("*missing required 'organization_id' claim*");
        }

        [Fact]
        public void VerifyOtpVerificationToken_NumericExpClaim_IsMissingNotString()
        {
            // Upstream requires every claim to be a string; exp as a JSON number fails.
            string jwt = SignTestToken(Es256Header, FullClaimsJson.Replace("\"9999999999999\"", "9999999999999"));

            Action act = () => Crypto.VerifyOtpVerificationToken(jwt, TestPublicKeyHex);
            act.Should().Throw<InvalidOperationException>().WithMessage("*missing required 'exp' claim*");
        }

        [Fact]
        public void VerifyOtpVerificationToken_Null_Throws()
        {
            Action act = () => Crypto.VerifyOtpVerificationToken(null!);
            act.Should().Throw<ArgumentNullException>();
        }

        // ============================================================
        // EncryptOtpCodeToBundle
        // ============================================================

        /// upstream: tests/UpstreamSources/turnkey-crypto-2.15.0/ts-source/__tests__/crypto-test.ts:32 "HPKE Encryption and Decryption: hpkeEncrypt and hpkeDecrypt - end-to-end encryption and decryption"
        [Fact]
        public void EncryptOtpCodeToBundle_ValidBundle_DecryptsToOtpCodeAndPublicKey()
        {
            var tlsFetcher = new TestP256Signer();
            var target = Crypto.GenerateP256KeyPair();
            var session = Crypto.GenerateP256KeyPair();
            string bundle = tlsFetcher.SignTargetBundle(TargetData(target.PublicKeyUncompressed));

            string encrypted = Crypto.EncryptOtpCodeToBundle(
                "123456", bundle, session.PublicKey, tlsFetcher.PublicKeyHex);

            byte[] plain = DecryptBundle(encrypted, target.PrivateKey);
            System.Text.Encoding.UTF8.GetString(plain).Should().Be(
                "{\"otp_code\":\"123456\",\"public_key\":\"" + session.PublicKey + "\"}");
        }

        [Fact]
        public void EncryptOtpCodeToBundle_IsEncryptedToAFreshEphemeralKeyEachTime()
        {
            var tlsFetcher = new TestP256Signer();
            var target = Crypto.GenerateP256KeyPair();
            string bundle = tlsFetcher.SignTargetBundle(TargetData(target.PublicKeyUncompressed));

            string first = Crypto.EncryptOtpCodeToBundle("123456", bundle, "02ab", tlsFetcher.PublicKeyHex);
            string second = Crypto.EncryptOtpCodeToBundle("123456", bundle, "02ab", tlsFetcher.PublicKeyHex);

            first.Should().NotBe(second);
        }

        [Fact]
        public void EncryptOtpCodeToBundle_BadSignature_Throws()
        {
            var tlsFetcher = new TestP256Signer();
            var target = Crypto.GenerateP256KeyPair();
            string data = TargetData(target.PublicKeyUncompressed);
            string otherData = TargetData(Crypto.GenerateP256KeyPair().PublicKeyUncompressed);

            // Signature over different data, presented with this data.
            string bundle = BuildBundle(
                tlsFetcher.PublicKeyHex,
                tlsFetcher.SignDerHex(System.Text.Encoding.UTF8.GetBytes(otherData)),
                data);

            Action act = () => Crypto.EncryptOtpCodeToBundle("123456", bundle, "02ab", tlsFetcher.PublicKeyHex);
            act.Should().Throw<InvalidOperationException>()
               .WithMessage("OTP encryption target bundle signature verification failed");
        }

        [Fact]
        public void EncryptOtpCodeToBundle_MissingSignature_Throws()
        {
            var tlsFetcher = new TestP256Signer();
            string data = TargetData(Crypto.GenerateP256KeyPair().PublicKeyUncompressed);
            string bundle = "{\"enclaveQuorumPublic\":\"" + tlsFetcher.PublicKeyHex
                + "\",\"data\":\"" + Encoding.Uint8ArrayToHexString(System.Text.Encoding.UTF8.GetBytes(data)) + "\"}";

            Action act = () => Crypto.EncryptOtpCodeToBundle("123456", bundle, "02ab", tlsFetcher.PublicKeyHex);
            act.Should().Throw<InvalidOperationException>()
               .WithMessage("OTP encryption target bundle signature verification failed");
        }

        [Fact]
        public void EncryptOtpCodeToBundle_EnclaveKeyIsNotTheExpectedKey_ThrowsBeforeVerifying()
        {
            // A correctly self-signed bundle from a key other than the one the
            // caller pinned must be refused on the key comparison alone.
            var attacker = new TestP256Signer();
            var expected = new TestP256Signer();
            string bundle = attacker.SignTargetBundle(TargetData(Crypto.GenerateP256KeyPair().PublicKeyUncompressed));

            Action act = () => Crypto.EncryptOtpCodeToBundle("123456", bundle, "02ab", expected.PublicKeyHex);
            act.Should().Throw<InvalidOperationException>()
               .WithMessage("expected signer key " + expected.PublicKeyHex + " does not match signer key from bundle: "
                   + attacker.PublicKeyHex);
        }

        [Fact]
        public void EncryptOtpCodeToBundle_DefaultsToTheProductionTlsFetcherKey()
        {
            var tlsFetcher = new TestP256Signer();
            string bundle = tlsFetcher.SignTargetBundle(TargetData(Crypto.GenerateP256KeyPair().PublicKeyUncompressed));

            Action act = () => Crypto.EncryptOtpCodeToBundle("123456", bundle, "02ab");
            act.Should().Throw<InvalidOperationException>()
               .WithMessage("expected signer key " + Crypto.Constants.PRODUCTION_TLS_FETCHER_SIGN_PUBLIC_KEY + "*");
        }

        [Fact]
        public void EncryptOtpCodeToBundle_ProductionSignerKeyIsNotAccepted()
        {
            // The export/import signer key is a different trust anchor; a bundle
            // that claims it must not pass the OTP check.
            string data = TargetData(Crypto.GenerateP256KeyPair().PublicKeyUncompressed);
            string bundle = BuildBundle(Crypto.Constants.PRODUCTION_SIGNER_SIGN_PUBLIC_KEY, "3006020101020101", data);

            Action act = () => Crypto.EncryptOtpCodeToBundle("123456", bundle, "02ab");
            act.Should().Throw<InvalidOperationException>().WithMessage("*does not match signer key from bundle*");
        }

        [Fact]
        public void EncryptOtpCodeToBundle_MissingTargetPublic_Throws()
        {
            var tlsFetcher = new TestP256Signer();
            string bundle = tlsFetcher.SignTargetBundle("{\"organizationId\":\"test-org\"}");

            Action act = () => Crypto.EncryptOtpCodeToBundle("123456", bundle, "02ab", tlsFetcher.PublicKeyHex);
            act.Should().Throw<InvalidOperationException>().WithMessage("*targetPublic*");
        }

        [Fact]
        public void EncryptOtpCodeToBundle_NullArguments_Throw()
        {
            ((Action)(() => Crypto.EncryptOtpCodeToBundle(null!, "{}", "02ab"))).Should().Throw<ArgumentNullException>();
            ((Action)(() => Crypto.EncryptOtpCodeToBundle("1", null!, "02ab"))).Should().Throw<ArgumentNullException>();
            ((Action)(() => Crypto.EncryptOtpCodeToBundle("1", "{}", null!))).Should().Throw<ArgumentNullException>();
        }

        [Theory]
        [InlineData("not+base64url")]
        [InlineData("bm90IGpzb24")]
        [InlineData("_w")]
        public void VerifyOtpVerificationToken_MalformedHeaderSegment_ThrowsInvalidOperation(string header)
        {
            Action act = () => Crypto.VerifyOtpVerificationToken(header + ".e30.AAAA", TestPublicKeyHex);

            act.Should().Throw<InvalidOperationException>()
                .WithMessage("invalid JWT: header segment is not base64url UTF-8 JSON");
        }

        [Fact]
        public void VerifyOtpVerificationToken_SignatureNotBase64Url_Throws()
        {
            string jwt = B64Url("{\"alg\":\"ES256\",\"typ\":\"JWT\"}") + "." + B64Url("{}") + ".abc+def/";

            Action act = () => Crypto.VerifyOtpVerificationToken(jwt, TestPublicKeyHex);

            act.Should().Throw<InvalidOperationException>()
                .WithMessage("OTP verification token signature is invalid");
        }

        [Fact]
        public void VerifyOtpVerificationToken_PayloadNotUtf8_Throws()
        {
            string jwt = SignTestTokenSegments(B64Url("{\"alg\":\"ES256\",\"typ\":\"JWT\"}"), "_w");

            Action act = () => Crypto.VerifyOtpVerificationToken(jwt, TestPublicKeyHex);

            act.Should().Throw<InvalidOperationException>()
                .WithMessage("invalid JWT: payload segment is not canonical base64url UTF-8");
        }

        [Fact]
        public void VerifyOtpVerificationToken_PayloadNotJson_Throws()
        {
            string jwt = SignTestToken("{\"alg\":\"ES256\",\"typ\":\"JWT\"}", "not json");

            Action act = () => Crypto.VerifyOtpVerificationToken(jwt, TestPublicKeyHex);

            act.Should().Throw<InvalidOperationException>()
                .WithMessage("invalid JWT: payload is not valid JSON");
        }

        [Fact]
        public void EncryptOtpCodeToBundle_BundleNotJson_ThrowsJsonException()
        {
            Action act = () => Crypto.EncryptOtpCodeToBundle("123456", "not json", "02ab");

            act.Should().Throw<JsonException>();
        }

        // The cases are built here because xunit replaces a lone surrogate in
        // InlineData with U+FFFD.
        [Theory]
        [InlineData(0, "otpCode")]
        [InlineData(1, "otpCode")]
        [InlineData(2, "publicKey")]
        public void EncryptOtpCodeToBundle_UnpairedSurrogate_Throws(int scenario, string parameterName)
        {
            string high = ((char)0xD800).ToString();
            string low = ((char)0xDC00).ToString();
            string otpCode = scenario == 0 ? high + "x" : scenario == 1 ? "12" + low + "34" : "123456";
            string publicKey = scenario == 2 ? "02ab" + high : "02ab";

            Action act = () => Crypto.EncryptOtpCodeToBundle(otpCode, "{}", publicKey);

            var thrown = act.Should().ThrowExactly<ArgumentException>()
                .WithMessage("cannot encrypt an OTP code bundle containing ill-formed UTF-16: "
                    + parameterName + " has an unpaired surrogate at index *")
                .Which;
            thrown.ParamName.Should().Be(parameterName);
            thrown.Message.Should().NotContain("sign");
        }

        // A JSON decoder that keeps "\ud800" as a lone surrogate can hand the
        // caller a bundle string that JsonDocument.Parse would reject with an
        // undocumented ArgumentException.
        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public void EncryptOtpCodeToBundle_BundleWithUnpairedSurrogate_ThrowsJsonException(int scenario)
        {
            var tlsFetcher = new TestP256Signer();
            var target = Crypto.GenerateP256KeyPair();
            string bundle = tlsFetcher.SignTargetBundle(TargetData(target.PublicKeyUncompressed));
            string lone = ((char)(scenario == 0 ? 0xD800 : 0xDC00)).ToString();
            // Inside a JSON string value and between tokens.
            string poisoned = scenario == 0
                ? bundle.Insert(bundle.IndexOf("\"data\":\"", StringComparison.Ordinal) + 8, lone)
                : lone + bundle;

            Action act = () => Crypto.EncryptOtpCodeToBundle("123456", poisoned, "02ab", tlsFetcher.PublicKeyHex);

            act.Should().ThrowExactly<JsonException>()
                .WithMessage("OTP encryption target bundle is not valid JSON: it has an unpaired surrogate*");
        }

        [Fact]
        public void EncryptOtpCodeToBundle_SurrogatePair_IsKept()
        {
            var tlsFetcher = new TestP256Signer();
            var target = Crypto.GenerateP256KeyPair();
            string bundle = tlsFetcher.SignTargetBundle(TargetData(target.PublicKeyUncompressed));
            string otpCode = "12" + char.ConvertFromUtf32(0x1F600) + "34";

            string encrypted = Crypto.EncryptOtpCodeToBundle(otpCode, bundle, "02ab", tlsFetcher.PublicKeyHex);

            using var plain = JsonDocument.Parse(DecryptBundle(encrypted, target.PrivateKey));
            plain.RootElement.GetProperty("otp_code").GetString().Should().Be(otpCode);
        }

        [Fact]
        public void Constants_TlsFetcherKey_IsTheUpstreamValue()
        {
            Crypto.Constants.PRODUCTION_TLS_FETCHER_SIGN_PUBLIC_KEY.Should().Be(
                "046b4f88421f76b6ba418afc2ea1d8ced671337d7db6b80478a60d8531bf8f17fa9a512f0fef96fc0c9b4cd9dff70b34992e520ce04c79d931f6ff6296b547d201");
            Crypto.Constants.PRODUCTION_TLS_FETCHER_SIGN_PUBLIC_KEY.Should().NotBe(
                Crypto.Constants.PRODUCTION_SIGNER_SIGN_PUBLIC_KEY);
        }

        // ============================================================
        // Helpers
        // ============================================================

        private static string B64Url(string json)
        {
            return Encoding.StringToBase64UrlString(json);
        }

        /// <summary>
        /// Upstream signTestToken: ES256 over a single SHA-256 of
        /// <c>header.payload</c>, raw r||s signature, signed with the upstream
        /// test private key.
        /// </summary>
        private static string SignTestToken(string headerJson, string payloadJson)
        {
            return SignTestTokenSegments(B64Url(headerJson), B64Url(payloadJson));
        }

        private static string SignTestTokenSegments(string headerB64, string payloadB64)
        {
            string signingInput = headerB64 + "." + payloadB64;
            byte[] digest;
            using (var sha256 = System.Security.Cryptography.SHA256.Create())
            {
                digest = sha256.ComputeHash(System.Text.Encoding.UTF8.GetBytes(signingInput));
            }

            var curve = ECNamedCurveTable.GetByName(CryptoConstants.CURVE_NAME);
            var domain = new ECDomainParameters(curve.Curve, curve.G, curve.N, curve.H, curve.GetSeed());
            var key = new ECPrivateKeyParameters(new BigInteger(TestPrivateKeyHex, 16), domain);
            var ecdsa = new ECDsaSigner(new HMacDsaKCalculator(DigestUtilities.GetDigest("SHA-256")));
            ecdsa.Init(true, key);
            var rs = ecdsa.GenerateSignature(digest);

            var raw = new byte[64];
            Org.BouncyCastle.Utilities.BigIntegers.AsUnsignedByteArray(rs[0], raw, 0, 32);
            Org.BouncyCastle.Utilities.BigIntegers.AsUnsignedByteArray(rs[1], raw, 32, 32);
            return signingInput + "." + Encoding.Base64StringToBase64UrlEncodedString(Convert.ToBase64String(raw));
        }

        private static string TargetData(string targetPublicUncompressed)
        {
            return "{\"organizationId\":\"test-org\",\"targetPublic\":\"" + targetPublicUncompressed + "\"}";
        }

        private static string BuildBundle(string enclaveQuorumPublic, string dataSignatureHex, string dataJson)
        {
            return "{\"version\":\"v1.0.0\",\"data\":\""
                + Encoding.Uint8ArrayToHexString(System.Text.Encoding.UTF8.GetBytes(dataJson))
                + "\",\"dataSignature\":\"" + dataSignatureHex
                + "\",\"enclaveQuorumPublic\":\"" + enclaveQuorumPublic + "\"}";
        }

        private static byte[] DecryptBundle(string formattedBundle, string receiverPrivateKey)
        {
            using var doc = JsonDocument.Parse(formattedBundle);
            string encappedPublic = doc.RootElement.GetProperty("encappedPublic").GetString()!;
            string ciphertext = doc.RootElement.GetProperty("ciphertext").GetString()!;
            return Crypto.HpkeDecrypt(new Crypto.HpkeDecryptParams
            {
                CiphertextBuf = Encoding.Uint8ArrayFromHexString(ciphertext),
                EncappedKeyBuf = Encoding.Uint8ArrayFromHexString(encappedPublic),
                ReceiverPriv = receiverPrivateKey,
            });
        }

        /// <summary>Throwaway P-256 key pair standing in for the TLS fetcher enclave.</summary>
        private sealed class TestP256Signer
        {
            private readonly ECPrivateKeyParameters _priv;

            public string PublicKeyHex { get; }

            public TestP256Signer()
            {
                var curve = ECNamedCurveTable.GetByName(CryptoConstants.CURVE_NAME);
                var domain = new ECDomainParameters(curve.Curve, curve.G, curve.N, curve.H, curve.GetSeed());
                var generator = new Org.BouncyCastle.Crypto.Generators.ECKeyPairGenerator();
                generator.Init(new ECKeyGenerationParameters(domain, new SecureRandom()));
                var pair = generator.GenerateKeyPair();
                _priv = (ECPrivateKeyParameters)pair.Private;
                PublicKeyHex = Encoding.Uint8ArrayToHexString(((ECPublicKeyParameters)pair.Public).Q.GetEncoded(false));
            }

            /// <summary>DER ECDSA-SHA256 signature over <paramref name="message"/>, hex encoded.</summary>
            public string SignDerHex(byte[] message)
            {
                var signer = SignerUtilities.GetSigner("SHA-256withECDSA");
                signer.Init(true, _priv);
                signer.BlockUpdate(message, 0, message.Length);
                return Encoding.Uint8ArrayToHexString(signer.GenerateSignature());
            }

            /// <summary>An OTP encryption target bundle over <paramref name="dataJson"/>, signed by this key.</summary>
            public string SignTargetBundle(string dataJson)
            {
                return BuildBundle(
                    PublicKeyHex, SignDerHex(System.Text.Encoding.UTF8.GetBytes(dataJson)), dataJson);
            }
        }
    }
}

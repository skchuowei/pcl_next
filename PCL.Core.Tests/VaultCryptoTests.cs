using System.Security.Cryptography;
using System.Text;
using PCL.Core.Sync;

namespace PCL.Core.Tests;

/// <summary>
/// 账号与同步密码学核心的黄金测试向量。向量值由独立实现算出后固化，
/// 三端（Windows / Linux / Android）必须逐条通过，见《docs/协议/账号与同步协议.md》。
/// </summary>
public class VaultCryptoTests
{
    private const string Password = "correct horse battery staple";
    private const string SaltHex = "000102030405060708090a0b0c0d0e0f";
    private const string VaultKeyHex = "101112131415161718191a1b1c1d1e1f202122232425262728292a2b2c2d2e2f";
    private const string ItemNonceHex = "a0a1a2a3a4a5a6a7a8a9aaab";
    private const string WrapNonceHex = "b0b1b2b3b4b5b6b7b8b9babb";
    private const string RecoveryNonceHex = "c0c1c2c3c4c5c6c7c8c9cacb";
    private const string RecoveryKeyHex = "404142434445464748494a4b4c4d4e4f505152535455565758595a5b5c5d5e5f";
    private const string UserId = "3f0e8f7a-1b2c-4d5e-8f90-1234567890ab";
    private const string ItemId = "a:00112233445566778899aabbccddeeff";
    private const long ItemVersion = 7;
    private const string PlaintextJson = "{\"v\":1,\"kind\":\"mc_account\",\"data\":{\"type\":\"legacy\",\"name\":\"Steve\"}}";

    private const string ExpectedMasterKey = "ef177144eec9420cbc1093d2a8b344a92bc506d0d4ec9c028dd19f8324d8c1e6";
    private const string ExpectedItemKey = "5fe2e09fdb0790823b25676f3a597fc7a80a0979a5cd530b82dd38aa03272cdf";
    private const string ExpectedItemIdKey = "9af67b6edd7cca3e26ebb7e31ef04669bb34354843eb728e08455d0240a3b476";
    private const string ExpectedItemCipher = "640f118e77a7ba789f62c3f188eadaea3472bea7dcd007e35ee4857c806aca6e3c36fe172f39f4d0173902d75f3f88a7a9a71effed56977e7453e215b1fc686b9476c4";
    private const string ExpectedItemTag = "93d3409c4284d344f207317b5b6a4df6";
    private const string ExpectedItemEnvelope = "UENMVgEAAAygoaKjpKWmp6ipqqsAQ2QPEY53p7p4n2LD8Yjq2uo0cr6n3NAH417khXyAaspuPDb-Fy859NAXOQLXXz-Ip6mnHv_tVpd-dFPiFbH8aGuUdsST00CcQoTTRPIHMXtbak32";
    private const string ExpectedPasswordWrapEnvelope = "UENMVgEBEAwAAQIDBAUGBwgJCgsMDQ4PsLGys7S1tre4ubq7ACD7Ndu9q3JryDYkMFiI0xGMak4DDL6LND5YMPp24_kMDs_0DhCzqtjcqH2dybfNktQ";
    private const string ExpectedRecoveryKey = "cd40651a4daa608b4c33c6d9c632bc0840adf128cecb3abab8e07986de1ae3a1";
    private const string ExpectedRecoveryWrapEnvelope = "UENMVgEAAAzAwcLDxMXGx8jJyssAIMWGf6dunwrnKzqCbgeSJqVfTW2KYS1A5IlhD0cbUljeoREFl3kMAwwOqa5J-JleXw";
    private const string ExpectedSettingItemId = "s:b8cf6310014cf29cf6f494c227e83fb1";
    private const string ExpectedProfileItemId = "p:2187232484909fbed1976d11fc815e11";

    private static byte[] Hex(string value) => Convert.FromHexString(value);
    private static string HexOf(ReadOnlySpan<byte> value) => Convert.ToHexString(value).ToLowerInvariant();
    private static byte[] Plaintext => Encoding.UTF8.GetBytes(PlaintextJson);
    private static byte[] VaultKey => Hex(VaultKeyHex);

    [Fact]
    public void DeriveMasterKey_MatchesVector()
    {
        Assert.Equal(ExpectedMasterKey, HexOf(VaultCrypto.DeriveMasterKey(Password, Hex(SaltHex))));
    }

    [Fact]
    public void DeriveItemAndIdKeys_MatchVectors()
    {
        Assert.Equal(ExpectedItemKey, HexOf(VaultCrypto.DeriveItemKey(VaultKey)));
        Assert.Equal(ExpectedItemIdKey, HexOf(VaultCrypto.DeriveItemIdKey(VaultKey)));
    }

    [Fact]
    public void DeriveRecoveryKey_MatchesVector()
    {
        Assert.Equal(ExpectedRecoveryKey, HexOf(VaultCrypto.DeriveRecoveryKey(Hex(RecoveryKeyHex))));
    }

    [Fact]
    public void EncryptItem_MatchesVector()
    {
        var envelope = VaultCrypto.EncryptItem(Hex(ExpectedItemKey), Hex(ItemNonceHex), UserId, ItemId, ItemVersion, Plaintext);
        Assert.Equal(ExpectedItemCipher, HexOf(envelope.Ciphertext));
        Assert.Equal(ExpectedItemTag, HexOf(envelope.Tag));
        Assert.Equal(ExpectedItemEnvelope, envelope.ToBase64Url());
    }

    [Fact]
    public void EncryptItem_RoundTrip()
    {
        var envelope = VaultCrypto.EncryptItem(Hex(ExpectedItemKey), Hex(ItemNonceHex), UserId, ItemId, ItemVersion, Plaintext);
        var parsed = VaultEnvelope.FromBase64Url(envelope.ToBase64Url());
        Assert.Equal(Plaintext, VaultCrypto.DecryptItem(Hex(ExpectedItemKey), UserId, ItemId, ItemVersion, parsed));
    }

    [Fact]
    public void DecryptItem_DetectsTamper()
    {
        var envelope = VaultCrypto.EncryptItem(Hex(ExpectedItemKey), Hex(ItemNonceHex), UserId, ItemId, ItemVersion, Plaintext);
        var tampered = envelope.ToBytes();
        tampered[^17] ^= 0x01; // 翻转密文最后一个字节
        Assert.ThrowsAny<CryptographicException>(() =>
            VaultCrypto.DecryptItem(Hex(ExpectedItemKey), UserId, ItemId, ItemVersion, VaultEnvelope.Parse(tampered)));
    }

    [Fact]
    public void DecryptItem_BindsAad()
    {
        var envelope = VaultCrypto.EncryptItem(Hex(ExpectedItemKey), Hex(ItemNonceHex), UserId, ItemId, ItemVersion, Plaintext);
        Assert.ThrowsAny<CryptographicException>(() =>
            VaultCrypto.DecryptItem(Hex(ExpectedItemKey), UserId, ItemId, ItemVersion + 1, envelope));
        Assert.ThrowsAny<CryptographicException>(() =>
            VaultCrypto.DecryptItem(Hex(ExpectedItemKey), UserId, "a:ffffffffffffffffffffffffffffffff", ItemVersion, envelope));
    }

    [Fact]
    public void EncryptVaultKeyWithPassword_MatchesVector()
    {
        var envelope = VaultCrypto.EncryptVaultKeyWithPassword(Password, Hex(SaltHex), Hex(WrapNonceHex), UserId, VaultKey);
        Assert.Equal(ExpectedPasswordWrapEnvelope, envelope.ToBase64Url());
        Assert.Equal(VaultKdfKind.Pbkdf2Sha256_600000, envelope.Kdf);
        Assert.Equal(Hex(SaltHex), envelope.Salt);
    }

    [Fact]
    public void DecryptVaultKeyWithPassword_RoundTrip()
    {
        var envelope = VaultCrypto.WrapVaultKeyWithPassword(Password, UserId, VaultKey);
        Assert.Equal(VaultKey, VaultCrypto.DecryptVaultKeyWithPassword(Password, UserId, envelope));
    }

    [Fact]
    public void DecryptVaultKeyWithPassword_WrongPasswordThrows()
    {
        var envelope = VaultCrypto.WrapVaultKeyWithPassword(Password, UserId, VaultKey);
        Assert.ThrowsAny<CryptographicException>(() =>
            VaultCrypto.DecryptVaultKeyWithPassword(Password + "x", UserId, envelope));
    }

    [Fact]
    public void EncryptVaultKeyWithRecoveryKey_MatchesVector()
    {
        var envelope = VaultCrypto.EncryptVaultKeyWithRecoveryKey(Hex(RecoveryKeyHex), Hex(RecoveryNonceHex), UserId, VaultKey);
        Assert.Equal(ExpectedRecoveryWrapEnvelope, envelope.ToBase64Url());
        Assert.Equal(VaultKdfKind.None, envelope.Kdf);
        Assert.Empty(envelope.Salt);
    }

    [Fact]
    public void DecryptVaultKeyWithRecoveryKey_RoundTrip()
    {
        var envelope = VaultCrypto.EncryptVaultKeyWithRecoveryKey(Hex(RecoveryKeyHex), Hex(RecoveryNonceHex), UserId, VaultKey);
        Assert.Equal(VaultKey, VaultCrypto.DecryptVaultKeyWithRecoveryKey(Hex(RecoveryKeyHex), UserId, envelope));
    }

    [Fact]
    public void ItemIds_MatchVectors()
    {
        var idKey = Hex(ExpectedItemIdKey);
        Assert.Equal(ExpectedSettingItemId, VaultCrypto.ComputeSettingItemId(idKey, "UiLauncherTheme"));
        Assert.Equal(ExpectedProfileItemId, VaultCrypto.ComputeProfileItemId(idKey));
    }

    [Fact]
    public void Envelope_SerializeRoundTrip()
    {
        var envelope = VaultCrypto.EncryptItem(Hex(ExpectedItemKey), Hex(ItemNonceHex), UserId, ItemId, ItemVersion, Plaintext);
        var parsed = VaultEnvelope.Parse(envelope.ToBytes());
        Assert.Equal(envelope.Version, parsed.Version);
        Assert.Equal(envelope.Kdf, parsed.Kdf);
        Assert.Equal(envelope.Salt, parsed.Salt);
        Assert.Equal(envelope.Nonce, parsed.Nonce);
        Assert.Equal(envelope.Ciphertext, parsed.Ciphertext);
        Assert.Equal(envelope.Tag, parsed.Tag);
    }

    [Fact]
    public void Envelope_RejectsBadMagic()
    {
        var bytes = VaultCrypto.EncryptItem(Hex(ExpectedItemKey), Hex(ItemNonceHex), UserId, ItemId, ItemVersion, Plaintext).ToBytes();
        bytes[0] = (byte)'X';
        Assert.Throws<FormatException>(() => VaultEnvelope.Parse(bytes));
    }

    [Fact]
    public void RecoveryKey_Base32RoundTrip()
    {
        var key = Hex(RecoveryKeyHex);
        string encoded = VaultCrypto.EncodeRecoveryKey(key);
        Assert.Contains('-', encoded);
        Assert.Equal(key, VaultCrypto.DecodeRecoveryKey(encoded));
        Assert.Equal(key, VaultCrypto.DecodeRecoveryKey(encoded.ToLowerInvariant().Replace("-", "")));
    }
}

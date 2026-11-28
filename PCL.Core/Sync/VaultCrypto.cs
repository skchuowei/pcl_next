using System;
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace PCL.Core.Sync
{
    /// <summary>
    /// 保险库信封使用的 KDF 类型。写入信封头部，供未来升级（如 Argon2id）时区分。
    /// </summary>
    public enum VaultKdfKind : byte
    {
        /// <summary>密钥由调用方提供（条目加密、恢复密钥包裹）。</summary>
        None = 0,

        /// <summary>PBKDF2-HMAC-SHA256，600 000 次，16 字节盐。</summary>
        Pbkdf2Sha256_600000 = 1
    }

    /// <summary>
    /// 保险库密文信封（v1）。二进制格式固定，便于三端共用与测试向量比对：
    /// <code>
    /// 0        4   magic "PCLV"
    /// 4        1   version = 1
    /// 5        1   kdf（0=None / 1=PBKDF2-SHA256-600000）
    /// 6        1   saltLen（0 或 16）
    /// 7        1   nonceLen（固定 12）
    /// 8        n   salt
    /// ...      12  nonce
    /// ...      2   ciphertextLen（大端）
    /// ...      n   ciphertext
    /// ...      16  tag
    /// </code>
    /// 传输时用 base64url（无填充）。服务端只把它当不透明字符串存放。
    /// </summary>
    public sealed class VaultEnvelope
    {
        private static ReadOnlySpan<byte> Magic => "PCLV"u8;

        public const byte CurrentVersion = 1;
        public const int NonceSize = 12;
        public const int SaltSize = 16;
        public const int TagSize = 16;
        private const int HeaderSize = 8;

        public byte Version { get; }
        public VaultKdfKind Kdf { get; }
        public byte[] Salt { get; }
        public byte[] Nonce { get; }
        public byte[] Ciphertext { get; }
        public byte[] Tag { get; }

        private VaultEnvelope(byte version, VaultKdfKind kdf, byte[] salt, byte[] nonce, byte[] ciphertext, byte[] tag)
        {
            Version = version;
            Kdf = kdf;
            Salt = salt;
            Nonce = nonce;
            Ciphertext = ciphertext;
            Tag = tag;
        }

        internal static VaultEnvelope Create(VaultKdfKind kdf, byte[] salt, byte[] nonce, byte[] ciphertext, byte[] tag)
        {
            if (nonce.Length != NonceSize) throw new ArgumentException("nonce 必须为 12 字节", nameof(nonce));
            if (tag.Length != TagSize) throw new ArgumentException("tag 必须为 16 字节", nameof(tag));
            if (kdf == VaultKdfKind.None && salt.Length != 0) throw new ArgumentException("无 KDF 时 salt 必须为空", nameof(salt));
            if (kdf == VaultKdfKind.Pbkdf2Sha256_600000 && salt.Length != SaltSize) throw new ArgumentException("PBKDF2 需要 16 字节盐", nameof(salt));
            return new VaultEnvelope(CurrentVersion, kdf, salt, nonce, ciphertext, tag);
        }

        /// <summary>序列化为二进制信封。</summary>
        public byte[] ToBytes()
        {
            int total = HeaderSize + Salt.Length + Nonce.Length + 2 + Ciphertext.Length + Tag.Length;
            var buffer = new byte[total];
            var span = buffer.AsSpan();
            Magic.CopyTo(span);
            span[4] = Version;
            span[5] = (byte)Kdf;
            span[6] = (byte)Salt.Length;
            span[7] = (byte)Nonce.Length;
            int offset = HeaderSize;
            Salt.CopyTo(span[offset..]);
            offset += Salt.Length;
            Nonce.CopyTo(span[offset..]);
            offset += Nonce.Length;
            BinaryPrimitives.WriteUInt16BigEndian(span[offset..], checked((ushort)Ciphertext.Length));
            offset += 2;
            Ciphertext.CopyTo(span[offset..]);
            offset += Ciphertext.Length;
            Tag.CopyTo(span[offset..]);
            return buffer;
        }

        /// <summary>从二进制信封解析；格式不合法直接抛 <see cref="FormatException"/>。</summary>
        public static VaultEnvelope Parse(ReadOnlySpan<byte> data)
        {
            if (data.Length < HeaderSize + NonceSize + 2 + TagSize)
                throw new FormatException("信封长度不足");
            if (!data[..4].SequenceEqual(Magic))
                throw new FormatException("信封魔数不匹配");
            byte version = data[4];
            if (version != CurrentVersion)
                throw new FormatException($"不支持的信封版本：{version}");
            var kdf = (VaultKdfKind)data[5];
            if (kdf != VaultKdfKind.None && kdf != VaultKdfKind.Pbkdf2Sha256_600000)
                throw new FormatException($"不支持的 KDF：{data[5]}");
            int saltLen = data[6];
            int nonceLen = data[7];
            if (nonceLen != NonceSize)
                throw new FormatException("nonce 长度必须为 12");
            if (kdf == VaultKdfKind.None && saltLen != 0)
                throw new FormatException("无 KDF 时不允许携带盐");
            if (kdf == VaultKdfKind.Pbkdf2Sha256_600000 && saltLen != SaltSize)
                throw new FormatException("PBKDF2 盐长度必须为 16");
            int offset = HeaderSize;
            if (data.Length < offset + saltLen + nonceLen + 2 + TagSize)
                throw new FormatException("信封长度不足");
            var salt = data.Slice(offset, saltLen).ToArray();
            offset += saltLen;
            var nonce = data.Slice(offset, nonceLen).ToArray();
            offset += nonceLen;
            int cipherLen = BinaryPrimitives.ReadUInt16BigEndian(data[offset..]);
            offset += 2;
            if (data.Length != offset + cipherLen + TagSize)
                throw new FormatException("密文长度与信封声明不一致");
            var cipher = data.Slice(offset, cipherLen).ToArray();
            offset += cipherLen;
            var tag = data.Slice(offset, TagSize).ToArray();
            return new VaultEnvelope(version, kdf, salt, nonce, cipher, tag);
        }

        /// <summary>base64url（无填充）编码。</summary>
        public string ToBase64Url()
        {
            return Convert.ToBase64String(ToBytes()).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        /// <summary>从 base64url 解析。</summary>
        public static VaultEnvelope FromBase64Url(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) throw new FormatException("信封为空");
            string padded = text.Replace('-', '+').Replace('_', '/');
            switch (padded.Length % 4)
            {
                case 2: padded += "=="; break;
                case 3: padded += "="; break;
                case 1: throw new FormatException("base64url 长度非法");
            }
            return Parse(Convert.FromBase64String(padded));
        }
    }

    /// <summary>
    /// 账号与同步的零知识密码学核心（v1）。只依赖 BCL，供 GUI / CLI / 三平台共用。
    /// <para>
    /// 密钥层级：登录密码 → PBKDF2 → <c>K_master</c>（只用于包裹保险库密钥）；
    /// 随机 <c>K_vault</c> → HKDF → <c>K_item</c>（条目加密）与 <c>K_id</c>（不透明条目 ID）；
    /// 恢复密钥 → HKDF → <c>K_recovery</c>（包裹同一个 <c>K_vault</c>）。
    /// 修改主密码只需重新包裹 <c>K_vault</c>，无需重加密全部条目。
    /// </para>
    /// </summary>
    public static class VaultCrypto
    {
        public const int KeySize = 32;
        public const int SaltSize = VaultEnvelope.SaltSize;
        public const int NonceSize = VaultEnvelope.NonceSize;
        public const int TagSize = VaultEnvelope.TagSize;
        public const int Pbkdf2Iterations = 600_000;
        public const byte SchemeVersion = 1;
        public const string PasswordWrapPurpose = "password";
        public const string RecoveryWrapPurpose = "recovery";

        private static ReadOnlySpan<byte> ItemKeyInfo => "pclnext/items/v1"u8;
        private static ReadOnlySpan<byte> ItemIdKeyInfo => "pclnext/item-ids/v1"u8;
        private static ReadOnlySpan<byte> RecoveryKeyInfo => "pclnext/recovery-kek/v1"u8;

        /// <summary>从登录密码派生包裹密钥。<paramref name="password"/> 先做 NFKC 归一化。</summary>
        public static byte[] DeriveMasterKey(string password, ReadOnlySpan<byte> salt)
        {
            if (salt.Length != SaltSize) throw new ArgumentException("盐必须为 16 字节", nameof(salt));
            string normalized = (password ?? string.Empty).Normalize(NormalizationForm.FormKC);
            return Rfc2898DeriveBytes.Pbkdf2(
                Encoding.UTF8.GetBytes(normalized), salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, KeySize);
        }

        /// <summary>生成随机保险库密钥（32 字节）。</summary>
        public static byte[] GenerateVaultKey() => RandomNumberGenerator.GetBytes(KeySize);

        /// <summary>生成随机盐（16 字节）。</summary>
        public static byte[] GenerateSalt() => RandomNumberGenerator.GetBytes(SaltSize);

        /// <summary>生成随机 nonce（12 字节）。</summary>
        public static byte[] GenerateNonce() => RandomNumberGenerator.GetBytes(NonceSize);

        /// <summary>由保险库密钥派生条目加密密钥。</summary>
        public static byte[] DeriveItemKey(byte[] vaultKey)
        {
            ValidateKey(vaultKey, nameof(vaultKey));
            return HKDF.DeriveKey(HashAlgorithmName.SHA256, vaultKey, KeySize, null, ItemKeyInfo.ToArray());
        }

        /// <summary>由保险库密钥派生条目 ID 密钥（用于把设置键名变成不透明 ID）。</summary>
        public static byte[] DeriveItemIdKey(byte[] vaultKey)
        {
            ValidateKey(vaultKey, nameof(vaultKey));
            return HKDF.DeriveKey(HashAlgorithmName.SHA256, vaultKey, KeySize, null, ItemIdKeyInfo.ToArray());
        }

        /// <summary>由 32 字节恢复密钥派生恢复包裹密钥。</summary>
        public static byte[] DeriveRecoveryKey(ReadOnlySpan<byte> recoveryKey)
        {
            if (recoveryKey.Length != KeySize) throw new ArgumentException("恢复密钥必须为 32 字节", nameof(recoveryKey));
            return HKDF.DeriveKey(HashAlgorithmName.SHA256, recoveryKey.ToArray(), KeySize, null, RecoveryKeyInfo.ToArray());
        }

        /// <summary>新建账号条目 ID：<c>a:</c> + 32 位小写十六进制（16 字节随机）。</summary>
        public static string NewAccountItemId()
        {
            return "a:" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        }

        /// <summary>设置条目 ID：对键名做 HMAC 后取前 16 字节，服务端看不到键名。</summary>
        public static string ComputeSettingItemId(byte[] itemIdKey, string settingKey)
        {
            ValidateKey(itemIdKey, nameof(itemIdKey));
            if (string.IsNullOrEmpty(settingKey)) throw new ArgumentException("设置键不能为空", nameof(settingKey));
            var mac = HMACSHA256.HashData(itemIdKey, Encoding.UTF8.GetBytes("setting:" + settingKey));
            return "s:" + Convert.ToHexString(mac.AsSpan(0, 16)).ToLowerInvariant();
        }

        /// <summary>启动器级聚合条目 ID。</summary>
        public static string ComputeProfileItemId(byte[] itemIdKey)
        {
            ValidateKey(itemIdKey, nameof(itemIdKey));
            var mac = HMACSHA256.HashData(itemIdKey, "profile:launcher"u8.ToArray());
            return "p:" + Convert.ToHexString(mac.AsSpan(0, 16)).ToLowerInvariant();
        }

        /// <summary>加密一个同步条目。AAD 绑定用户、条目、版本与方案版本，防止跨条重放。</summary>
        public static VaultEnvelope EncryptItem(byte[] itemKey, ReadOnlySpan<byte> nonce, string userId, string itemId,
            long version, ReadOnlySpan<byte> plaintext)
        {
            ValidateKey(itemKey, nameof(itemKey));
            ValidateAadPart(userId, nameof(userId));
            ValidateAadPart(itemId, nameof(itemId));
            if (version < 0) throw new ArgumentOutOfRangeException(nameof(version));
            if (nonce.Length != NonceSize) throw new ArgumentException("nonce 必须为 12 字节", nameof(nonce));
            byte[] aad = BuildItemAad(userId, itemId, version);
            var cipher = new byte[plaintext.Length];
            var tag = new byte[TagSize];
            using var gcm = new AesGcm(itemKey, TagSize);
            gcm.Encrypt(nonce, plaintext, cipher, tag, aad);
            return VaultEnvelope.Create(VaultKdfKind.None, Array.Empty<byte>(), nonce.ToArray(), cipher, tag);
        }

        /// <summary>解密一个同步条目；密钥、AAD 或密文任一不符都会抛 <see cref="CryptographicException"/>。</summary>
        public static byte[] DecryptItem(byte[] itemKey, string userId, string itemId, long version, VaultEnvelope envelope)
        {
            ValidateKey(itemKey, nameof(itemKey));
            ValidateAadPart(userId, nameof(userId));
            ValidateAadPart(itemId, nameof(itemId));
            if (version < 0) throw new ArgumentOutOfRangeException(nameof(version));
            if (envelope is null) throw new ArgumentNullException(nameof(envelope));
            if (envelope.Kdf != VaultKdfKind.None || envelope.Salt.Length != 0)
                throw new CryptographicException("条目信封不应携带 KDF 或盐");
            byte[] aad = BuildItemAad(userId, itemId, version);
            var plaintext = new byte[envelope.Ciphertext.Length];
            using var gcm = new AesGcm(itemKey, TagSize);
            gcm.Decrypt(envelope.Nonce, envelope.Ciphertext, envelope.Tag, plaintext, aad);
            return plaintext;
        }

        /// <summary>用登录密码包裹保险库密钥（确定性版本，测试向量使用）。</summary>
        public static VaultEnvelope EncryptVaultKeyWithPassword(string password, ReadOnlySpan<byte> salt,
            ReadOnlySpan<byte> nonce, string userId, ReadOnlySpan<byte> vaultKey)
        {
            if (vaultKey.Length != KeySize) throw new ArgumentException("保险库密钥必须为 32 字节", nameof(vaultKey));
            ValidateAadPart(userId, nameof(userId));
            byte[] masterKey = DeriveMasterKey(password, salt);
            try
            {
                return EncryptWithKey(masterKey, VaultKdfKind.Pbkdf2Sha256_600000, salt.ToArray(), nonce,
                    BuildWrapAad(PasswordWrapPurpose, userId), vaultKey);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(masterKey);
            }
        }

        /// <summary>用登录密码解包保险库密钥；密码错误时抛 <see cref="CryptographicException"/>。</summary>
        public static byte[] DecryptVaultKeyWithPassword(string password, string userId, VaultEnvelope envelope)
        {
            if (envelope is null) throw new ArgumentNullException(nameof(envelope));
            ValidatePasswordEnvelope(envelope);
            byte[] masterKey = DeriveMasterKey(password, envelope.Salt);
            try
            {
                return DecryptWithKey(masterKey, envelope, BuildWrapAad(PasswordWrapPurpose, userId));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(masterKey);
            }
        }

        /// <summary>用密码包裹保险库密钥（随机盐 / nonce）。</summary>
        public static VaultEnvelope WrapVaultKeyWithPassword(string password, string userId, ReadOnlySpan<byte> vaultKey)
        {
            return EncryptVaultKeyWithPassword(password, GenerateSalt(), GenerateNonce(), userId, vaultKey);
        }

        /// <summary>用 32 字节恢复密钥包裹保险库密钥（确定性版本）。</summary>
        public static VaultEnvelope EncryptVaultKeyWithRecoveryKey(ReadOnlySpan<byte> recoveryKey, ReadOnlySpan<byte> nonce,
            string userId, ReadOnlySpan<byte> vaultKey)
        {
            if (vaultKey.Length != KeySize) throw new ArgumentException("保险库密钥必须为 32 字节", nameof(vaultKey));
            ValidateAadPart(userId, nameof(userId));
            byte[] recoveryKek = DeriveRecoveryKey(recoveryKey);
            try
            {
                return EncryptWithKey(recoveryKek, VaultKdfKind.None, Array.Empty<byte>(), nonce,
                    BuildWrapAad(RecoveryWrapPurpose, userId), vaultKey);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(recoveryKek);
            }
        }

        /// <summary>用恢复密钥解包保险库密钥。</summary>
        public static byte[] DecryptVaultKeyWithRecoveryKey(ReadOnlySpan<byte> recoveryKey, string userId, VaultEnvelope envelope)
        {
            if (envelope is null) throw new ArgumentNullException(nameof(envelope));
            if (envelope.Kdf != VaultKdfKind.None || envelope.Salt.Length != 0)
                throw new CryptographicException("恢复包裹不应携带 KDF 或盐");
            byte[] recoveryKek = DeriveRecoveryKey(recoveryKey);
            try
            {
                return DecryptWithKey(recoveryKek, envelope, BuildWrapAad(RecoveryWrapPurpose, userId));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(recoveryKek);
            }
        }

        /// <summary>恢复密钥展示编码：RFC 4648 Base32（大写、无填充、按 4 字符分组）。</summary>
        public static string EncodeRecoveryKey(ReadOnlySpan<byte> key)
        {
            const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
            if (key.Length == 0) throw new ArgumentException("恢复密钥不能为空", nameof(key));
            var sb = new StringBuilder((key.Length * 8 + 4) / 5 + key.Length / 2);
            int buffer = 0, bits = 0, group = 0;
            foreach (byte b in key)
            {
                buffer = (buffer << 8) | b;
                bits += 8;
                while (bits >= 5)
                {
                    bits -= 5;
                    if (group == 4) { sb.Append('-'); group = 0; }
                    sb.Append(alphabet[(buffer >> bits) & 0x1F]);
                    group++;
                }
            }
            if (bits > 0)
            {
                if (group == 4) { sb.Append('-'); group = 0; }
                sb.Append(alphabet[(buffer << (5 - bits)) & 0x1F]);
            }
            return sb.ToString();
        }

        /// <summary>解析恢复密钥展示编码（忽略连字符、空白与大小写）。</summary>
        public static byte[] DecodeRecoveryKey(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) throw new FormatException("恢复密钥为空");
            const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
            var output = new List<byte>(32);
            int buffer = 0, bits = 0;
            foreach (char raw in text)
            {
                if (raw == '-' || char.IsWhiteSpace(raw)) continue;
                char c = char.ToUpperInvariant(raw);
                int value = alphabet.IndexOf(c);
                if (value < 0) throw new FormatException($"非法 Base32 字符：{raw}");
                buffer = (buffer << 5) | value;
                bits += 5;
                if (bits >= 8)
                {
                    bits -= 8;
                    output.Add((byte)((buffer >> bits) & 0xFF));
                }
            }
            if (bits > 0 && (buffer & ((1 << bits) - 1)) != 0)
                throw new FormatException("恢复密钥尾部填充非法");
            return output.ToArray();
        }

        private static VaultEnvelope EncryptWithKey(byte[] key, VaultKdfKind kdf, byte[] salt, ReadOnlySpan<byte> nonce,
            byte[] aad, ReadOnlySpan<byte> plaintext)
        {
            if (nonce.Length != NonceSize) throw new ArgumentException("nonce 必须为 12 字节", nameof(nonce));
            var cipher = new byte[plaintext.Length];
            var tag = new byte[TagSize];
            using var gcm = new AesGcm(key, TagSize);
            gcm.Encrypt(nonce, plaintext, cipher, tag, aad);
            return VaultEnvelope.Create(kdf, salt, nonce.ToArray(), cipher, tag);
        }

        private static byte[] DecryptWithKey(byte[] key, VaultEnvelope envelope, byte[] aad)
        {
            var plaintext = new byte[envelope.Ciphertext.Length];
            using var gcm = new AesGcm(key, TagSize);
            gcm.Decrypt(envelope.Nonce, envelope.Ciphertext, envelope.Tag, plaintext, aad);
            return plaintext;
        }

        private static byte[] BuildItemAad(string userId, string itemId, long version)
        {
            return Encoding.UTF8.GetBytes(
                $"pclnext|v1|item|{userId}|{itemId}|{version.ToString(CultureInfo.InvariantCulture)}|{SchemeVersion}");
        }

        private static byte[] BuildWrapAad(string purpose, string userId)
        {
            return Encoding.UTF8.GetBytes($"pclnext|v1|wrap|{purpose}|{userId}");
        }

        private static void ValidateKey(byte[] key, string paramName)
        {
            if (key is null || key.Length != KeySize) throw new ArgumentException("密钥必须为 32 字节", paramName);
        }

        private static void ValidateAadPart(string value, string paramName)
        {
            if (string.IsNullOrEmpty(value)) throw new ArgumentException("AAD 字段不能为空", paramName);
            if (value.Contains('|')) throw new ArgumentException("AAD 字段不能包含分隔符 |", paramName);
        }

        private static void ValidatePasswordEnvelope(VaultEnvelope envelope)
        {
            if (envelope.Kdf != VaultKdfKind.Pbkdf2Sha256_600000 || envelope.Salt.Length != SaltSize)
                throw new CryptographicException("密码包裹必须使用 PBKDF2 与 16 字节盐");
        }
    }
}

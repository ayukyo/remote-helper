using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RemoteHelper;

/// <summary>
/// Encrypted backup envelope shared with the Linux client. The passphrase is
/// independent of the local vault and is used only to derive this backup key.
/// </summary>
internal static class CredentialBackup
{
    public const string Format = "remote-helper-backup";
    public const int Version = 1;
    public const int KdfIterations = 600000;
    public const int MaxPlaintextBytes = 20 * 1024 * 1024;
    public const int MaxEnvelopeChars = 32 * 1024 * 1024;
    private const int TagBytes = 16;
    private static readonly byte[] Aad = Encoding.UTF8.GetBytes("RemoteHelper.Backup.v1");

    private static ArgumentException InvalidBackup()
        => new("无法解密备份：口令不正确，或备份内容不完整、已被修改。");

    private static void ValidatePassphrase(string passphrase)
    {
        if (passphrase is null || passphrase.Length < 12)
            throw new ArgumentException("备份口令至少需要 12 个字符。");
        if (passphrase.Length > 1024)
            throw new ArgumentException("备份口令过长。");
    }

    public static string Create(string passphrase, byte[] plaintext, byte[]? salt = null, byte[]? nonce = null)
    {
        ValidatePassphrase(passphrase);
        if (plaintext is null || plaintext.Length < 1 || plaintext.Length > MaxPlaintextBytes)
            throw new ArgumentException("加密备份内容为空或超过 20 MiB 上限。");
        salt ??= RandomNumberGenerator.GetBytes(16);
        nonce ??= RandomNumberGenerator.GetBytes(12);
        if (salt.Length != 16 || nonce.Length != 12)
            throw new ArgumentException("备份加密参数长度不正确。");

        byte[]? key = null;
        byte[]? ciphertext = null;
        try
        {
            key = Rfc2898DeriveBytes.Pbkdf2(passphrase, salt, KdfIterations, HashAlgorithmName.SHA256, 32);
            ciphertext = new byte[plaintext.Length + TagBytes];
            using (var aes = new AesGcm(key, TagBytes))
                aes.Encrypt(nonce, plaintext, ciphertext.AsSpan(0, plaintext.Length),
                    ciphertext.AsSpan(plaintext.Length, TagBytes), Aad);

            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                writer.WriteString("format", Format);
                writer.WriteNumber("version", Version);
                writer.WriteString("kdf", "pbkdf2-sha256");
                writer.WriteNumber("iterations", KdfIterations);
                writer.WriteString("cipher", "aes-256-gcm");
                writer.WriteString("salt", Convert.ToBase64String(salt));
                writer.WriteString("nonce", Convert.ToBase64String(nonce));
                writer.WriteString("ciphertext", Convert.ToBase64String(ciphertext));
                writer.WriteEndObject();
            }
            string envelope = Encoding.UTF8.GetString(stream.ToArray());
            if (envelope.Length > MaxEnvelopeChars)
                throw new ArgumentException("备份超过 32 MiB 上限，请减少需要备份的连接或私钥后再试。");
            return envelope;
        }
        finally
        {
            if (key is not null) CryptographicOperations.ZeroMemory(key);
            if (ciphertext is not null) CryptographicOperations.ZeroMemory(ciphertext);
        }
    }

    public static byte[] Open(string raw, string passphrase)
    {
        ValidatePassphrase(passphrase);
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > MaxEnvelopeChars) throw InvalidBackup();
        JsonDocument document;
        try { document = JsonDocument.Parse(raw); }
        catch (JsonException) { throw InvalidBackup(); }
        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !TryString(root, "format", out string? format) || format != Format
                || !root.TryGetProperty("version", out JsonElement versionElement)
                || versionElement.ValueKind != JsonValueKind.Number || !versionElement.TryGetInt32(out int version) || version != Version
                || !TryString(root, "kdf", out string? kdf) || kdf != "pbkdf2-sha256"
                || !root.TryGetProperty("iterations", out JsonElement iterationsElement)
                || iterationsElement.ValueKind != JsonValueKind.Number || !iterationsElement.TryGetInt32(out int iterations) || iterations != KdfIterations
                || !TryString(root, "cipher", out string? cipher) || cipher != "aes-256-gcm"
                || !TryString(root, "salt", out string? saltText) || !TryString(root, "nonce", out string? nonceText)
                || !TryString(root, "ciphertext", out string? ciphertextText))
                throw InvalidBackup();
            byte[] salt, nonce, ciphertext;
            try
            {
                salt = Convert.FromBase64String(saltText!);
                nonce = Convert.FromBase64String(nonceText!);
                ciphertext = Convert.FromBase64String(ciphertextText!);
            }
            catch (FormatException) { throw InvalidBackup(); }
            if (salt.Length != 16 || nonce.Length != 12 || ciphertext.Length < TagBytes + 1
                || ciphertext.Length - TagBytes > MaxPlaintextBytes)
                throw InvalidBackup();
            byte[]? key = null;
            byte[]? plaintext = null;
            try
            {
                key = Rfc2898DeriveBytes.Pbkdf2(passphrase, salt, KdfIterations, HashAlgorithmName.SHA256, 32);
                plaintext = new byte[ciphertext.Length - TagBytes];
                using (var aes = new AesGcm(key, TagBytes))
                    aes.Decrypt(nonce, ciphertext.AsSpan(0, plaintext.Length), ciphertext.AsSpan(plaintext.Length, TagBytes),
                        plaintext, Aad);
                byte[] result = plaintext;
                plaintext = null;
                return result;
            }
            catch (CryptographicException) { throw InvalidBackup(); }
            finally
            {
                if (key is not null) CryptographicOperations.ZeroMemory(key);
                if (plaintext is not null) CryptographicOperations.ZeroMemory(plaintext);
            }
        }
    }

    private static bool TryString(JsonElement root, string name, out string? value)
    {
        value = null;
        if (!root.TryGetProperty(name, out JsonElement element) || element.ValueKind != JsonValueKind.String) return false;
        value = element.GetString();
        return value is not null;
    }
}

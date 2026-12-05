using System;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace EyeChat.SmsMail;

/// <summary>
/// Fichier JSON chiffré par mot de passe (AES-256-GCM, clé PBKDF2-SHA256, contenu compressé), même enveloppe que les exports
/// EyeChat. Sert aux fichiers qui contiennent des textes de dossiers et voyagent entre deux machines.
/// </summary>
public static class SealedJson
{
    public const int MinimumPasswordLength = 10;
    private const int Iterations = 600_000;
    private const string Aad = "EYECHAT-SEALED-1";

    public static byte[] Encrypt(string json, string password, string format)
    {
        if (string.IsNullOrEmpty(password) || password.Length < MinimumPasswordLength)
            throw new InvalidOperationException($"Le mot de passe doit contenir au moins {MinimumPasswordLength} caractères.");
        byte[] plain;
        using (var buffer = new MemoryStream())
        {
            using (var gzip = new GZipStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
                gzip.Write(Encoding.UTF8.GetBytes(json));
            plain = buffer.ToArray();
        }
        var salt = RandomNumberGenerator.GetBytes(16);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, Iterations, HashAlgorithmName.SHA256, 32);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(nonce, plain, cipher, tag, Encoding.ASCII.GetBytes(Aad + "|" + format));
        }
        finally { CryptographicOperations.ZeroMemory(key); }
        var envelope = new
        {
            format, version = 1, cipher = "AES-256-GCM", kdf = "PBKDF2-SHA256", iterations = Iterations, compression = "gzip",
            salt = Convert.ToBase64String(salt), nonce = Convert.ToBase64String(nonce),
            tag = Convert.ToBase64String(tag), data = Convert.ToBase64String(cipher)
        };
        return JsonSerializer.SerializeToUtf8Bytes(envelope, new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>Déchiffre un fichier du format attendu ; refuse un autre format, un mauvais mot de passe ou un fichier modifié.</summary>
    public static string Decrypt(byte[] file, string password, string format)
    {
        JsonElement root;
        try { root = JsonDocument.Parse(file).RootElement; }
        catch (JsonException) { throw new InvalidDataException("Ce fichier n'est pas un fichier EyeChat chiffré."); }
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("format", out var f) || f.GetString() != format)
            throw new InvalidDataException("Ce fichier n'est pas du type attendu.");
        byte[] Get(string name) => Convert.FromBase64String(root.GetProperty(name).GetString()!);
        var iterations = root.GetProperty("iterations").GetInt32();
        if (iterations is < 100_000 or > 10_000_000) throw new InvalidDataException("Fichier chiffré invalide.");
        var key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password ?? ""), Get("salt"), iterations, HashAlgorithmName.SHA256, 32);
        var cipher = Get("data");
        var plain = new byte[cipher.Length];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(Get("nonce"), cipher, Get("tag"), plain, Encoding.ASCII.GetBytes(Aad + "|" + format));
        }
        catch (CryptographicException) { throw new InvalidOperationException("Mot de passe incorrect ou fichier modifié."); }
        finally { CryptographicOperations.ZeroMemory(key); }
        using var gzip = new GZipStream(new MemoryStream(plain), CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}

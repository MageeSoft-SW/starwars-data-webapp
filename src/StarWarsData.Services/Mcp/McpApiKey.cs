using System.Security.Cryptography;
using System.Text;

namespace StarWarsData.Services.Mcp;

/// <summary>
/// MCP client keys (spec 049, ADR-016): <c>swd_mcp_&lt;keyId&gt;_&lt;secret&gt;</c>, where keyId is 6 and
/// secret 43 base62 characters (≈ 256 bits). Only the key id and an HMAC-SHA256 of the secret
/// under a server-side pepper are stored, so a database dump cannot be used to check guesses.
/// </summary>
public static class McpApiKey
{
    public const string Prefix = "swd_mcp_";
    public const int KeyIdLength = 6;
    public const int SecretLength = 43;

    const string Alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

    /// <summary>A fresh key. <paramref name="key"/> is shown to the owner once and never stored.</summary>
    public static (string Key, string KeyId, string Secret) Generate()
    {
        var keyId = RandomBase62(KeyIdLength);
        var secret = RandomBase62(SecretLength);
        return ($"{Prefix}{keyId}_{secret}", keyId, secret);
    }

    /// <summary>Splits a presented key. False for anything not in the exact format.</summary>
    public static bool TryParse(string? presented, out string keyId, out string secret)
    {
        keyId = secret = "";
        if (presented is null || presented.Length != Prefix.Length + KeyIdLength + 1 + SecretLength || !presented.StartsWith(Prefix, StringComparison.Ordinal))
            return false;
        var rest = presented.AsSpan(Prefix.Length);
        if (rest[KeyIdLength] != '_')
            return false;
        var id = rest[..KeyIdLength];
        var sec = rest[(KeyIdLength + 1)..];
        if (!IsBase62(id) || !IsBase62(sec))
            return false;
        keyId = id.ToString();
        secret = sec.ToString();
        return true;
    }

    /// <summary>base64(HMAC-SHA256(pepper, secret)).</summary>
    public static string Hash(string pepper, string secret)
    {
        if (string.IsNullOrEmpty(pepper))
            throw new InvalidOperationException("Settings:McpKeyPepper is not configured.");
        return Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(pepper), Encoding.UTF8.GetBytes(secret)));
    }

    /// <summary>Fixed-time comparison of a secret against a stored hash.</summary>
    public static bool Verify(string pepper, string secret, string storedHash)
    {
        byte[] expected;
        try
        {
            expected = Convert.FromBase64String(storedHash);
        }
        catch (FormatException)
        {
            return false;
        }
        var actual = HMACSHA256.HashData(Encoding.UTF8.GetBytes(pepper), Encoding.UTF8.GetBytes(secret));
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    static string RandomBase62(int length)
    {
        Span<char> chars = stackalloc char[length];
        for (var i = 0; i < length; i++)
            chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        return new string(chars);
    }

    static bool IsBase62(ReadOnlySpan<char> s)
    {
        foreach (var c in s)
            if (!char.IsAsciiLetterOrDigit(c))
                return false;
        return true;
    }
}

/// <summary>MCP scopes and which tool needs which (spec 049 contracts/mcp-tools.md).</summary>
public static class McpScopes
{
    /// <summary>The knowledge-graph, keyword and analytics tools — no OpenAI cost.</summary>
    public const string KgRead = "swdata:kg.read";

    /// <summary><c>semantic_search</c> — one OpenAI embedding per call.</summary>
    public const string SemanticSearch = "swdata:search.semantic";

    public static readonly IReadOnlyList<string> All = [KgRead, SemanticSearch];

    public static string RequiredFor(string toolName) => toolName == ToolNames.GraphRAG.SemanticSearch ? SemanticSearch : KgRead;
}

using System.Collections.Concurrent;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Social.Posting;

namespace Social.Listening;

/// <summary>Finds the key an account signs with, from the account's DID document.</summary>
public interface IDidKeys
{
    /// <summary>The account's signing key as its DID document gives it (a multibase string), or null.</summary>
    Task<string?> SigningKeyAsync(string did, CancellationToken cancellationToken);
}

/// <summary>Reads DID documents from the PLC directory, or from the account's own site for did:web.</summary>
public sealed class DidKeys(IHttpClientFactory clients, IOptions<ListeningOptions> options, TimeProvider time) : IDidKeys
{
    public const string HttpClient = "did";
    private static readonly TimeSpan Keep = TimeSpan.FromHours(1);
    private readonly ConcurrentDictionary<string, (string? Key, DateTimeOffset At)> known = new(StringComparer.Ordinal);

    public async Task<string?> SigningKeyAsync(string did, CancellationToken cancellationToken)
    {
        if (known.TryGetValue(did, out var kept) && time.GetUtcNow() - kept.At < Keep)
        {
            return kept.Key;
        }
        Uri? address = did switch
        {
            _ when did.StartsWith("did:plc:", StringComparison.Ordinal) => new Uri(options.Value.PlcDirectory, Uri.EscapeDataString(did)),
            _ when did.StartsWith("did:web:", StringComparison.Ordinal) && Uri.CheckHostName(did[8..]) == UriHostNameType.Dns
                => new Uri($"https://{did[8..]}/.well-known/did.json"),
            _ => null,
        };
        if (address is null)
        {
            return null;
        }
        string? key = null;
        using var response = await clients.CreateClient(HttpClient).GetAsync(address, cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (document.RootElement.TryGetProperty("verificationMethod", out var methods) && methods.ValueKind == JsonValueKind.Array)
            {
                foreach (var method in methods.EnumerateArray())
                {
                    if (method.TryGetProperty("id", out var id) && id.GetString() is { } name
                        && (name == "#atproto" || name == did + "#atproto")
                        && method.TryGetProperty("publicKeyMultibase", out var multibase))
                    {
                        key = multibase.GetString();
                    }
                }
            }
        }
        known[did] = (key, time.GetUtcNow());
        return key;
    }
}

/// <summary>
/// Who is asking. Bluesky sends each request with a short-lived token signed
/// by the viewer's own account key, naming the viewer, this service and the
/// call. A request without one that checks out has no viewer.
/// </summary>
public sealed class FeedViewers(IDidKeys keys, IOptions<ListeningOptions> options, TimeProvider time)
{
    /// <summary>The call that asks for a page of the feed.</summary>
    public const string Skeleton = "app.bsky.feed.getFeedSkeleton";

    /// <summary>The call that brings a viewer's signals.</summary>
    public const string Interactions = "app.bsky.feed.sendInteractions";

    /// <summary>The name a feed's service goes by in a DID document.</summary>
    public const string ServiceName = "#bsky_fg";

    private const int MaxToken = 4096;
    private static readonly TimeSpan Skew = TimeSpan.FromSeconds(30);

    private static readonly BigInteger K256P = Hex("FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFEFFFFFC2F");
    private static readonly BigInteger P256P = Hex("FFFFFFFF00000001000000000000000000000000FFFFFFFFFFFFFFFFFFFFFFFF");
    private static readonly BigInteger P256B = Hex("5AC635D8AA3A93E7B3EBBD55769886BC651D06B0CC53B0F63BCE3C3E27D2604B");

    /// <summary>The accounts the feed answers, as configured: handles and DIDs, lower case.</summary>
    public IReadOnlySet<string> Allowed { get; } = options.Value.FeedViewers
        .Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(v => v.TrimStart('@').ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// The viewer's DID, when the request carries a token that is theirs, for
    /// us, for this call, and current. A token names us by our DID, with or
    /// without the name of the feed service on it.
    /// </summary>
    public async Task<string?> ViewerAsync(string? authorization, string audience, string call, CancellationToken cancellationToken)
    {
        if (authorization is null || !authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            || authorization.Length > MaxToken)
        {
            return null;
        }
        var parts = authorization[7..].Trim().Split('.');
        if (parts.Length != 3)
        {
            return null;
        }
        try
        {
            using var header = JsonDocument.Parse(Base64Url(parts[0]));
            using var claims = JsonDocument.Parse(Base64Url(parts[1]));
            var algorithm = Text(header.RootElement, "alg");
            var issuer = Text(claims.RootElement, "iss");
            // A token for another service, another call, or another time is nobody's.
            var named = Text(claims.RootElement, "aud");
            if (issuer is null || algorithm is not ("ES256K" or "ES256") || (named != audience && named != audience + ServiceName)
                || !claims.RootElement.TryGetProperty("exp", out var exp) || !exp.TryGetInt64(out var expires)
                || DateTimeOffset.FromUnixTimeSeconds(expires) + Skew < time.GetUtcNow()
                || (claims.RootElement.TryGetProperty("lxm", out var lxm) && lxm.GetString() != call))
            {
                return null;
            }
            var did = issuer.Split('#')[0];
            var multibase = await keys.SigningKeyAsync(did, cancellationToken);
            if (multibase is null || PublicKey(multibase) is not { } key)
            {
                return null;
            }
            using (key)
            {
                var signed = Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}");
                return key.VerifyData(signed, Base64Url(parts[2]), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)
                    ? did
                    : null;
            }
        }
        catch (Exception e) when (e is JsonException or FormatException or CryptographicException or HttpRequestException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// The key from its multibase form: base58, a two-byte code for the curve,
    /// then the point in its short form, which is opened out here because the
    /// platform's own import wants both coordinates.
    /// </summary>
    internal static ECDsa? PublicKey(string multibase)
    {
        if (multibase.Length < 2 || multibase[0] != 'z')
        {
            return null;
        }
        var bytes = Base58(multibase[1..]);
        if (bytes.Length != 35 || bytes[2] is not (2 or 3))
        {
            return null;
        }
        var (prime, curve, k256) = (bytes[0], bytes[1]) switch
        {
            (0xE7, 0x01) => (K256P, ECCurve.CreateFromFriendlyName("secp256k1"), true),
            (0x80, 0x24) => (P256P, ECCurve.NamedCurves.nistP256, false),
            _ => (BigInteger.Zero, default, false),
        };
        if (prime.IsZero)
        {
            return null;
        }
        var x = new BigInteger(bytes.AsSpan(3), isUnsigned: true, isBigEndian: true);
        var square = k256
            ? (BigInteger.ModPow(x, 3, prime) + 7) % prime
            : ((BigInteger.ModPow(x, 3, prime) - 3 * x + P256B) % prime + prime) % prime;
        // Both primes are 3 mod 4, so a square root is one power.
        var y = BigInteger.ModPow(square, (prime + 1) / 4, prime);
        if (y * y % prime != square)
        {
            return null;
        }
        if (y.IsEven != (bytes[2] == 2))
        {
            y = prime - y;
        }
        return ECDsa.Create(new ECParameters
        {
            Curve = curve,
            Q = new ECPoint { X = bytes[3..], Y = Fixed(y) },
        });
    }

    private static byte[] Fixed(BigInteger value)
    {
        var bytes = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        var fixedLength = new byte[32];
        bytes.CopyTo(fixedLength, 32 - bytes.Length);
        return fixedLength;
    }

    private static BigInteger Hex(string hex) => new(Convert.FromHexString(hex), isUnsigned: true, isBigEndian: true);

    internal static byte[] Base58(string text)
    {
        const string Alphabet = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";
        var value = BigInteger.Zero;
        foreach (var c in text)
        {
            var digit = Alphabet.IndexOf(c);
            if (digit < 0)
            {
                throw new FormatException("Not base58.");
            }
            value = value * 58 + digit;
        }
        var body = value.IsZero ? [] : value.ToByteArray(isUnsigned: true, isBigEndian: true);
        var zeros = text.TakeWhile(c => c == '1').Count();
        return [.. new byte[zeros], .. body];
    }

    private static byte[] Base64Url(string text)
    {
        var padded = text.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '='));
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

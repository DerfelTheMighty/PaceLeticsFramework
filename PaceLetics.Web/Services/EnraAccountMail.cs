using System.Net.Mail;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Identity.UI.Services;
using Microsoft.Extensions.Options;
using PaceLetics.Web.Configuration;

namespace PaceLetics.Web.Services;

/// <summary>One signed ENRA request delivers one account code using the existing SMTP sender.</summary>
public static class EnraAccountMail
{
    // Public verification key only. The corresponding private key is held by ENRA.
    private const string VerificationKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEFYqiNnAsZoRL9NygyYDqQTa/K1oLLYNXO3469WTdOnxHGdruoP2uLwligJ6Wr52s8xgfRDvye2Qdxydzzrb/kg==";
    private const string Path = "/integrations/enra/account-mail";
    private const string Protocol = "enra-v1";

    public static void MapEnraAccountMail(this WebApplication app)
    {
        var receiver = new Receiver(Convert.FromBase64String(VerificationKey), TimeProvider.System);
        app.MapGet(Path + "/ready", (HttpContext http, IOptions<SmtpOptions> settings) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var smtp = settings.Value;
            if (string.IsNullOrWhiteSpace(smtp.User) ||
                (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(SmtpOptions.PasswordEnvironmentVariable)) &&
                 string.IsNullOrWhiteSpace(smtp.Password)))
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            http.Response.Headers["X-Paceletics-Mail"] = Protocol;
            return Results.NoContent();
        });
        app.MapPost(Path, async (HttpContext http, IEmailSender sender) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var status = await receiver.DeliverAsync(http.Request, sender);
            if (status == StatusCodes.Status204NoContent)
                http.Response.Headers["X-Paceletics-Mail"] = Protocol;
            return Results.StatusCode(status);
        }).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(1024));
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record Payload(string to, string purpose, string code, long issuedAt, string nonce);

    // Per-process replay protection and a secondary SMTP budget. ENRA also
    // enforces persistent per-account, source and destination limits.
    public sealed class Receiver(byte[] publicKey, TimeProvider clock)
    {
        private readonly object gate = new();
        private readonly Dictionary<string, long> seen = new(StringComparer.Ordinal);
        private readonly Queue<long> sent = new();

        private static bool IsHex(string? value) =>
            value?.Length == 64 && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

        private bool Authentic(ReadOnlySpan<byte> body, string signature)
        {
            Span<byte> bytes = stackalloc byte[64];
            if (signature.Length != 88 || !Convert.TryFromBase64String(signature, bytes, out var length) ||
                length != bytes.Length) return false;
            using var verifier = ECDsa.Create();
            verifier.ImportSubjectPublicKeyInfo(publicKey, out _);
            ReadOnlySpan<byte> prefix = "ENRA account-mail v1\n"u8;
            Span<byte> data = stackalloc byte[prefix.Length + body.Length];
            prefix.CopyTo(data);
            body.CopyTo(data[prefix.Length..]);
            return verifier.VerifyData(data, bytes, HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }

        public async Task<int> DeliverAsync(HttpRequest request, IEmailSender sender)
        {
            if (!request.IsHttps || request.QueryString.HasValue || !request.HasJsonContentType()) return 400;
            var signature = request.Headers["X-Enra-Signature"].ToString();
            if (signature.Length != 88) return 401;
            if (request.ContentLength > 1024) return 413;
            var bytes = new byte[1025];
            var count = await request.Body.ReadAtLeastAsync(bytes.AsMemory(), bytes.Length, false, request.HttpContext.RequestAborted);
            if (count > 1024) return 413;
            if (!Authentic(bytes.AsSpan(0, count), signature)) return 401;

            Payload? input;
            try { input = JsonSerializer.Deserialize<Payload>(bytes.AsSpan(0, count)); }
            catch (JsonException) { return 400; }
            if (input is null || input.purpose is not ("verify" or "reset") ||
                !IsHex(input.code) || !IsHex(input.nonce) ||
                input.to is not { Length: > 3 and <= 254 } ||
                input.to.Any(c => !char.IsAsciiLetterOrDigit(c) && !"._%+-@".Contains(c)) ||
                !MailAddress.TryCreate(input.to, out var to) || to.Address != input.to ||
                !to.Host.Contains('.')) return 400;
            var now = clock.GetUtcNow().ToUnixTimeSeconds();
            if (input.issuedAt < now - 90 || input.issuedAt > now + 30) return 401;
            lock (gate)
            {
                foreach (var key in seen.Where(p => p.Value < now).Select(p => p.Key).ToArray())
                    seen.Remove(key);
                if (seen.ContainsKey(input.nonce)) return 409;
                while (sent.TryPeek(out var timestamp) && timestamp <= now - 3600) sent.Dequeue();
                if (sent.Count >= 120 || sent.Count(t => t > now - 60) >= 12) return 429;
                seen[input.nonce] = input.issuedAt + 90;
                sent.Enqueue(now);
            }

            var verify = input.purpose == "verify";
            var subject = verify ? "ENRA · E-Mail-Adresse bestätigen" : "ENRA · Passwort zurücksetzen";
            var reason = verify ? "deine E-Mail-Adresse bestätigen" : "dein Passwort zurücksetzen";
            var html = $"""
                <div lang="de" style="font:16px/1.5 system-ui,sans-serif;max-width:560px">
                  <h1 style="font-size:22px">{subject}</h1>
                  <p>Mit diesem Einmalcode kannst du in ENRA {reason}.</p>
                  <p style="font:17px monospace;word-break:break-all">{input.code}</p>
                  <p>Der Code gilt 15 Minuten. Gib ihn nur auf <b>enra.paceletics.app</b> ein. Gib ihn an niemanden weiter.</p>
                  <p>Falls du den Code nicht angefordert hast, kannst du diese Nachricht ignorieren.</p>
                </div>
                """;
            try
            {
                await sender.SendEmailAsync(to.Address, subject, html);
                return 204;
            }
            catch (Exception)
            {
                // SMTP exceptions can contain a mailbox address. Never echo or log the payload.
                return 503;
            }
        }
    }
}

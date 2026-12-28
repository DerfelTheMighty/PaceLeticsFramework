using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity.UI.Services;
using PaceLetics.Web.Services;

namespace PaceLetics.Tests;

public sealed class EnraAccountMailTests : IDisposable
{
    private const string Recipient = "runner+enra@example.test";
    private const string Header = "X-Enra-Signature";
    private static readonly string Code = new('c', 64);
    private readonly ECDsa signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly TestClock clock = new();
    private readonly FakeSender sender = new();
    private readonly EnraAccountMail.Receiver receiver;
    private int sequence;

    public EnraAccountMailTests()
    {
        receiver = new(signer.ExportSubjectPublicKeyInfo(), clock);
    }

    public void Dispose() => signer.Dispose();

    [Theory]
    [InlineData("verify", "ENRA · E-Mail-Adresse bestätigen")]
    [InlineData("reset", "ENRA · Passwort zurücksetzen")]
    public async Task SendsOnlyTheRequestedAccountTemplate(string purpose, string subject)
    {
        var request = Request(Payload(purpose: purpose));

        Assert.Equal(204, await Deliver(request));

        var mail = Assert.Single(sender.Messages);
        Assert.Equal(Recipient, mail.To);
        Assert.Equal(subject, mail.Subject);
        Assert.Contains(Code, mail.Body);
        Assert.Contains("15 Minuten", mail.Body);
        Assert.Contains("enra.paceletics.app", mail.Body);
        Assert.DoesNotContain(Recipient, mail.Body);
        Assert.DoesNotContain(request.Headers[Header].ToString(), mail.Body);
    }

    [Fact]
    public async Task OnlyTheAuthorizedSignatureOverTheExactBodyAllowsDelivery()
    {
        var json = Payload();
        var unsigned = Request(json);
        unsigned.Headers.Remove(Header);
        Assert.Equal(401, await Deliver(unsigned));

        var malformed = Request(json);
        malformed.Headers[Header] = new string('?', 88);
        Assert.Equal(401, await Deliver(malformed));

        using var unrelated = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Equal(401, await Deliver(Request(json, unrelated)));

        var tampered = Request(json);
        tampered.Body = new MemoryStream(Encoding.UTF8.GetBytes(json.Replace("runner", "friend")));
        Assert.Equal(401, await Deliver(tampered));
        Assert.Empty(sender.Messages);

        // A failed signature check must not consume the real request's nonce.
        Assert.Equal(204, await Deliver(Request(json)));
        Assert.Equal(Recipient, Assert.Single(sender.Messages).To);
    }

    [Fact]
    public async Task RejectsUnsafeTransportQueryContentAndOversizedBodies()
    {
        var insecure = Request(Payload());
        insecure.Scheme = "http";
        Assert.Equal(400, await Deliver(insecure));

        var query = Request(Payload());
        query.QueryString = new QueryString("?to=other@example.test");
        Assert.Equal(400, await Deliver(query));

        var plain = Request(Payload());
        plain.ContentType = "text/plain";
        Assert.Equal(400, await Deliver(plain));

        var oversized = new string(' ', 1025);
        Assert.Equal(413, await Deliver(Request(oversized)));
        var chunked = Request(oversized);
        chunked.ContentLength = null;
        Assert.Equal(413, await Deliver(chunked));
        Assert.Empty(sender.Messages);
    }

    [Fact]
    public async Task RejectsMalformedSignedPayloadsAndCustomMessageFields()
    {
        foreach (var json in new[]
        {
            "{", "null", "{}", Payload(purpose: "newsletter"),
            Payload(code: new string('g', 64)), Payload(code: "abc"), Payload(nonce: "invalid"),
            Payload()[..^1] + ",\"subject\":\"custom\"}",
            Payload()[..^1] + ",\"html\":\"extra content\"}"
        })
        {
            Assert.Equal(400, await Deliver(Request(json)));
        }
        Assert.Empty(sender.Messages);
    }

    [Theory]
    [InlineData("runner@example.test\r\nBcc: other@example.test")]
    [InlineData("runner@example.test,other@example.test")]
    [InlineData("runner@example.test;other@example.test")]
    [InlineData("Runner <runner@example.test>")]
    [InlineData("runner@localhost")]
    [InlineData("")]
    public async Task NeverForwardsInvalidOrMultipleRecipients(string to)
    {
        Assert.Equal(400, await Deliver(Request(Payload(to: to))));
        Assert.Empty(sender.Messages);
    }

    [Theory]
    [InlineData(-91)]
    [InlineData(31)]
    public async Task RejectsExpiredOrFutureDatedRequests(int seconds)
    {
        Assert.Equal(401, await Deliver(Request(Payload(offset: seconds))));
        Assert.Empty(sender.Messages);
    }

    [Fact]
    public async Task ReplayIsRejectedAcrossPurposesUntilTheOriginalRequestExpires()
    {
        var nonce = new string('a', 64);
        var original = Payload(nonce: nonce, offset: 30);
        Assert.Equal(204, await Deliver(Request(original)));
        Assert.Equal(409, await Deliver(Request(original)));
        clock.Advance(120);
        Assert.Equal(409, await Deliver(Request(Payload(purpose: "reset", nonce: nonce))));
        clock.Advance(1);
        Assert.Equal(401, await Deliver(Request(original)));
        Assert.Single(sender.Messages);
    }

    [Fact]
    public async Task AppliesBothMinuteAndHourBudgetsAndRecoversAfterExpiry()
    {
        for (var minute = 0; minute < 10; minute++)
        {
            for (var i = 0; i < 12; i++)
                Assert.Equal(204, await Deliver(Request(Payload())));
            Assert.Equal(429, await Deliver(Request(Payload())));
            clock.Advance(60);
        }
        Assert.Equal(429, await Deliver(Request(Payload())));
        Assert.Equal(120, sender.Attempts);
        clock.Advance(3000);
        Assert.Equal(204, await Deliver(Request(Payload())));
    }

    [Fact]
    public async Task SenderFailureDoesNotExposeErrorOrRetryDelivery()
    {
        var json = Payload();
        sender.Fail = true;
        Assert.Equal(503, await Deliver(Request(json)));
        sender.Fail = false;
        Assert.Equal(409, await Deliver(Request(json)));
        Assert.Equal(1, sender.Attempts);
        Assert.Empty(sender.Messages);
    }

    private Task<int> Deliver(HttpRequest request) => receiver.DeliverAsync(request, sender);

    private string Payload(string to = Recipient, string purpose = "verify", string? code = null,
        string? nonce = null, int offset = 0) => JsonSerializer.Serialize(new
        {
            to, purpose, code = code ?? Code,
            issuedAt = clock.GetUtcNow().ToUnixTimeSeconds() + offset,
            nonce = nonce ?? (++sequence).ToString("x64")
        });

    private HttpRequest Request(string json, ECDsa? key = null)
    {
        var body = Encoding.UTF8.GetBytes(json);
        var signature = (key ?? signer).SignData(Encoding.UTF8.GetBytes("ENRA account-mail v1\n" + json),
            HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var request = new DefaultHttpContext().Request;
        request.Scheme = "https";
        request.Method = "POST";
        request.Path = "/integrations/enra/account-mail";
        request.ContentType = "application/json; charset=utf-8";
        request.Headers[Header] = Convert.ToBase64String(signature);
        request.ContentLength = body.Length;
        request.Body = new MemoryStream(body);
        return request;
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(int seconds) => now = now.AddSeconds(seconds);
    }

    private sealed class FakeSender : IEmailSender
    {
        public List<(string To, string Subject, string Body)> Messages { get; } = [];
        public int Attempts { get; private set; }
        public bool Fail { get; set; }
        public Task SendEmailAsync(string email, string subject, string htmlMessage)
        {
            Attempts++;
            if (Fail) return Task.FromException(new InvalidOperationException($"Delivery failed for {email}"));
            Messages.Add((email, subject, htmlMessage));
            return Task.CompletedTask;
        }
    }
}

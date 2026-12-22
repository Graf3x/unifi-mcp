using System.Security.Cryptography;

namespace UnifiMcp.Tests;

/// <summary>
/// <see cref="ConsoleTransport"/>: how a request reaches the console. Trust is tested with real handshakes against a
/// <see cref="LoopbackConsole"/>; what happens above TLS, with <see cref="FakeUnifi"/>.
/// </summary>
public sealed class ConsoleTransportTests : IDisposable
{
    private const string Info = FakeUnifi.Prefix + "/v1/info";

    private readonly string _dir = Directory.CreateTempSubdirectory("unifi-transport").FullName;
    private readonly FakeUnifi _fake = new();

    public void Dispose() => Directory.Delete(_dir, true);

    /// <summary>Settings for the loopback console: no pin file, so only <paramref name="pin"/> counts.</summary>
    private Settings For(LoopbackConsole console, string? pin, CertTrust trust = CertTrust.Pin) =>
        Harness.NewSettings(_dir, pin: false) with { BaseUrl = console.Url, CertSha256 = pin, Trust = trust };

    private static Task<UnifiResponse> Get(ConsoleTransport transport, string path = Info) => transport.SendAsync(HttpMethod.Get, path, null, default);

    [Fact]
    public async Task The_pinned_certificate_lets_the_request_through_with_the_key()
    {
        using var cert = LoopbackConsole.NewCertificate();
        await using var console = await LoopbackConsole.StartAsync(cert);
        var r = await Get(new ConsoleTransport(For(console, LoopbackConsole.CertificateSha256(cert))));
        Assert.True(r.Ok);
        Assert.Equal([Harness.ApiKey], console.Keys);
    }

    [Fact]
    public async Task A_key_pin_survives_a_reissued_certificate_that_keeps_its_key()
    {
        using var rsa = RSA.Create(2048);
        using var before = LoopbackConsole.NewCertificate("CN=udm", rsa);
        using var after = LoopbackConsole.NewCertificate("CN=udm-renewed", rsa);
        await using var console = await LoopbackConsole.StartAsync(after);
        Assert.True((await Get(new ConsoleTransport(For(console, LoopbackConsole.KeySha256(before))))).Ok);
    }

    [Fact]
    public async Task A_certificate_off_the_pin_is_refused_named_and_never_sent_the_key()
    {
        using var presented = LoopbackConsole.NewCertificate();
        using var pinned = LoopbackConsole.NewCertificate();
        await using var console = await LoopbackConsole.StartAsync(presented);
        var settings = For(console, LoopbackConsole.CertificateSha256(pinned));

        var ex = await Assert.ThrowsAsync<UnifiError>(() => Get(new ConsoleTransport(settings)));
        Assert.Contains("does not match the pin", ex.Message);
        Assert.Contains(LoopbackConsole.CertificateSha256(presented), ex.Message);
        Assert.Contains(LoopbackConsole.KeySha256(presented), ex.Message);
        // Where to change it: the environment variable itself (fleet-key at most as an example), else the file.
        Assert.Matches(@"(?<!fleet-key )set UNIFI_CERT_SHA256", ex.Message);
        Assert.Contains(settings.CertPinFile, ex.Message);
        Assert.Empty(console.Keys);
    }

    [Fact]
    public async Task Every_one_of_many_refused_requests_at_once_names_the_certificate()
    {
        using var presented = LoopbackConsole.NewCertificate();
        using var pinned = LoopbackConsole.NewCertificate();
        await using var console = await LoopbackConsole.StartAsync(presented);
        var transport = new ConsoleTransport(For(console, LoopbackConsole.CertificateSha256(pinned)));

        var errors = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Assert.ThrowsAsync<UnifiError>(() => Get(transport))));
        Assert.All(errors, e => Assert.Contains(LoopbackConsole.CertificateSha256(presented), e.Message));
    }

    [Fact]
    public async Task A_console_that_hangs_up_after_a_refusal_is_not_blamed_on_the_certificate()
    {
        using var presented = LoopbackConsole.NewCertificate();
        using var pinned = LoopbackConsole.NewCertificate();
        await using var console = await LoopbackConsole.StartAsync(presented);
        var transport = new ConsoleTransport(For(console, LoopbackConsole.CertificateSha256(pinned)));
        await Assert.ThrowsAsync<UnifiError>(() => Get(transport));

        console.HangUp = true;
        var ex = await Assert.ThrowsAsync<UnifiError>(() => Get(transport));
        Assert.Contains("Could not reach the console", ex.Message);
        Assert.DoesNotContain(LoopbackConsole.CertificateSha256(presented), ex.Message);
    }

    [Fact]
    public async Task Ca_mode_refuses_a_self_signed_certificate_and_says_why()
    {
        using var cert = LoopbackConsole.NewCertificate();
        await using var console = await LoopbackConsole.StartAsync(cert);
        // A pin that matches changes nothing: CA mode does not read pins.
        var ex = await Assert.ThrowsAsync<UnifiError>(() => Get(new ConsoleTransport(For(console, LoopbackConsole.CertificateSha256(cert), CertTrust.Ca))));
        Assert.Contains("not trusted (", ex.Message);
        Assert.Contains("RemoteCertificateChainErrors", ex.Message);
        Assert.Contains("UNIFI_CERT_TRUST=ca", ex.Message);
        Assert.Contains(console.Url.Host, ex.Message);
        Assert.Contains(LoopbackConsole.CertificateSha256(cert), ex.Message);
        Assert.Empty(console.Keys);
    }

    [Fact]
    public async Task A_redirect_is_handed_back_never_followed()
    {
        using var cert = LoopbackConsole.NewCertificate();
        await using var console = await LoopbackConsole.StartAsync(cert);
        var r = await Get(new ConsoleTransport(For(console, LoopbackConsole.CertificateSha256(cert))), FakeUnifi.Prefix + "/v1/moved");
        Assert.Equal(302, r.Status);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Nothing_is_sent_until_key_and_pin_are_configured(bool key, bool pin)
    {
        var transport = new ConsoleTransport(Harness.NewSettings(_dir, key: key, pin: pin), _fake);
        var ex = await Assert.ThrowsAsync<UnifiNotConfigured>(() => Get(transport));
        Assert.Contains("not configured", ex.Message);
        Assert.Empty(_fake.Requests);
    }

    // untilSent has two guards, each tested alone here: the wait for a turn ends when it is cancelled, and a request
    // that got its turn is checked once more just before it goes (SessionTests drives both through a session's write).
    [Fact]
    public async Task A_request_ended_while_it_waits_for_its_turn_stops_waiting_at_once_and_is_never_sent()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _fake.Hold = r => r.Method == "GET" ? gate.Task : null;
        var transport = new ConsoleTransport(Harness.NewSettings(_dir), _fake);
        var busy = Enumerable.Range(0, ConsoleTransport.MaxInFlight).Select(_ => Get(transport)).ToList();
        for (var i = 0; i < 100 && _fake.Requests.Count < ConsoleTransport.MaxInFlight; i++) await Task.Delay(20);
        using var ended = new CancellationTokenSource();
        var write = transport.SendAsync(HttpMethod.Post, "/x", "{}", default, ended.Token);

        await ended.CancelAsync();
        // Every turn is still taken, so only the wait itself can have stopped it.
        await Assert.ThrowsAsync<UnifiNotSent>(() => write.WaitAsync(TimeSpan.FromSeconds(5)));
        gate.SetResult();
        await Task.WhenAll(busy);
        Assert.DoesNotContain(_fake.Requests, r => r.Method == "POST");
    }

    [Fact]
    public async Task A_request_ended_just_after_it_got_its_turn_is_never_sent()
    {
        using var ended = new CancellationTokenSource();
        var transport = new ConsoleTransport(Harness.NewSettings(_dir), _fake) { TurnTaken = ended.Cancel };

        await Assert.ThrowsAsync<UnifiNotSent>(() => transport.SendAsync(HttpMethod.Post, "/x", "{}", default, ended.Token));
        Assert.Empty(_fake.Requests);
        // The turn was given back.
        _fake.Route("GET", "/v1/info", "{}");
        transport.TurnTaken = null;
        var all = await Task.WhenAll(Enumerable.Range(0, ConsoleTransport.MaxInFlight).Select(_ => Get(transport)));
        Assert.All(all, r => Assert.True(r.Ok));
    }

    [Fact]
    public async Task The_key_goes_in_a_header_to_the_console_over_https()
    {
        _fake.Route("GET", "/v1/info", """{"applicationVersion":"11.0.97"}""");
        var r = await Get(new ConsoleTransport(Harness.NewSettings(_dir), _fake));
        Assert.True(r.Ok);
        var seen = Assert.Single(_fake.Requests);
        Assert.Equal(Harness.ApiKey, seen.ApiKey);
        Assert.Equal("https", seen.Scheme);
        Assert.Equal("192.168.1.1", seen.Host);
        Assert.Equal("/v1/info", seen.Path);
    }

    [Fact]
    public async Task A_console_answer_that_echoes_the_key_is_scrubbed()
    {
        _fake.Route("GET", "/v1/info", $$"""{"message":"bad key {{Harness.ApiKey}}"}""", 401);
        var r = await Get(new ConsoleTransport(Harness.NewSettings(_dir), _fake));
        Assert.False(r.Ok);
        Assert.DoesNotContain(Harness.ApiKey, r.Body);
    }

    // A JSON reader further on turns \u0054 back into T, so the key written with escapes is the key again once the
    // answer is parsed: by Redaction, by a composite tool, by the client.
    [Theory]
    [InlineData(200, false)]
    [InlineData(401, false)]
    [InlineData(200, true)]
    public async Task A_console_answer_that_echoes_the_key_as_json_escapes_is_scrubbed(int status, bool everyCharacter)
    {
        var key = Harness.ApiKey;
        // Every character escaped, in either hex case; or only some, as a serializer that escapes a few characters would.
        var escaped = string.Concat(key.Select((c, i) => everyCharacter || i % 3 == 0 ? (i % 2 == 0 ? $"\\u{(int)c:x4}" : $"\\u{(int)c:X4}") : c.ToString()));
        Assert.DoesNotContain(key, escaped);
        _fake.Route("GET", "/v1/info", $$"""{"note":"key {{escaped}} end","{{escaped}}":1,"plain":"{{key}}"}""", status);

        var r = await Get(new ConsoleTransport(Harness.NewSettings(_dir), _fake));

        Assert.DoesNotContain(escaped, r.Body);
        Assert.DoesNotContain(key, r.Body);
        using var parsed = System.Text.Json.JsonDocument.Parse(r.Body);
        Assert.Equal("key [redacted] end", parsed.RootElement.GetProperty("note").GetString());
        Assert.DoesNotContain(key, System.Text.Json.JsonSerializer.Serialize(parsed.RootElement, new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    }

    // JSON inside a JSON string doubles the backslash. The key goes there too, and what is left is still valid JSON.
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task A_key_behind_more_than_one_backslash_is_scrubbed_and_the_answer_stays_json(int backslashes)
    {
        var written = $"{new string('\\', backslashes)}u{(int)Harness.ApiKey[0]:x4}{Harness.ApiKey[1..]}";
        _fake.Route("GET", "/v1/info", $$"""{"note":"path C:\\x {{written}} end"}""");

        var r = await Get(new ConsoleTransport(Harness.NewSettings(_dir), _fake));

        Assert.DoesNotContain(Harness.ApiKey[1..], r.Body);
        using var parsed = System.Text.Json.JsonDocument.Parse(r.Body);
        Assert.Equal(@"path C:\x [redacted] end", parsed.RootElement.GetProperty("note").GetString());
    }

    [Fact]
    public async Task Escapes_that_do_not_spell_the_key_are_left_alone()
    {
        const string Body = """{"name":"caf\u00e9 \u0054EST-KEY-other","path":"C:\\users"}""";
        _fake.Route("GET", "/v1/info", Body);
        var r = await Get(new ConsoleTransport(Harness.NewSettings(_dir), _fake));
        Assert.Equal(Body, r.Body);
    }

    [Fact]
    public async Task A_transport_failure_never_carries_the_key()
    {
        _fake.Throw = new HttpRequestException($"boom {Harness.ApiKey}");
        var ex = await Assert.ThrowsAsync<UnifiError>(() => Get(new ConsoleTransport(Harness.NewSettings(_dir), _fake)));
        Assert.Contains("Could not reach the console", ex.Message);
        Assert.DoesNotContain(Harness.ApiKey, ex.Message);
    }

    [Fact]
    public async Task A_console_that_does_not_answer_in_time_says_so()
    {
        _fake.Throw = new TaskCanceledException("timed out");
        var ex = await Assert.ThrowsAsync<UnifiError>(() => Get(new ConsoleTransport(Harness.NewSettings(_dir), _fake)));
        Assert.Contains("did not answer in time", ex.Message);
    }
}

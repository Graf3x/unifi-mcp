using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;

namespace UnifiMcp.Tests;

public sealed class OAuthStoreTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"oauth-{Guid.NewGuid():N}.db");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

    private SqliteOAuthStore NewStore() => new(_path, _time);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var f in Directory.GetFiles(Path.GetDirectoryName(_path)!, Path.GetFileName(_path) + "*"))
            File.Delete(f);
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private AuthorizationCode Code(string hash) => new()
    {
        CodeHash = hash,
        ClientId = "c1",
        RedirectUri = "https://claude.ai/cb",
        CodeChallenge = "challenge",
        Scope = "mcp",
        User = new OAuthUser { Subject = "u1", Email = "a@b.c", Name = "A" },
        ExpiresAt = _time.GetUtcNow().AddMinutes(5),
    };

    private RefreshToken Refresh(string hash, string family = "f1") => new()
    {
        TokenHash = hash,
        ClientId = "c1",
        FamilyId = family,
        Scope = "mcp",
        User = new OAuthUser { Subject = "u1", Email = "a@b.c", Name = "A" },
        ExpiresAt = _time.GetUtcNow().AddDays(30),
    };

    [Fact]
    public async Task Code_redeems_once()
    {
        var store = NewStore();
        await store.SaveCodeAsync(Code("h1"));

        var first = await store.RedeemCodeAsync("h1");
        Assert.NotNull(first);
        Assert.Equal("c1", first.ClientId);
        Assert.Equal("u1", first.User.Subject);
        Assert.Null(await store.RedeemCodeAsync("h1"));
    }

    [Fact]
    public async Task Expired_code_does_not_redeem()
    {
        var store = NewStore();
        await store.SaveCodeAsync(Code("h1"));
        _time.Advance(TimeSpan.FromMinutes(6));
        Assert.Null(await store.RedeemCodeAsync("h1"));
    }

    [Fact]
    public async Task Parallel_redeem_has_one_winner()
    {
        var store = NewStore();
        await store.SaveCodeAsync(Code("h1"));
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => store.RedeemCodeAsync("h1"))));
        Assert.Equal(1, results.Count(r => r is not null));
    }

    [Fact]
    public async Task Revoking_one_family_does_not_block_another_family()
    {
        var store = NewStore();
        await store.SaveRefreshTokenAsync(Refresh("bad", "famA"));
        await store.SaveRefreshTokenAsync(Refresh("good", "famB"));
        await store.RevokeFamilyAsync("famA");

        Assert.True(await store.TryMarkRefreshTokenRedeemedAsync("good"));
        await store.SaveRefreshTokenAsync(Refresh("good2", "famB"));
        Assert.False((await store.GetRefreshTokenAsync("good2"))!.Revoked);
    }

    [Fact]
    public async Task Parallel_redeem_and_mark_stay_atomic_over_many_rounds()
    {
        var store = NewStore();
        for (var i = 0; i < 50; i++)
        {
            await store.SaveCodeAsync(Code($"c{i}"));
            await store.SaveRefreshTokenAsync(Refresh($"r{i}", $"f{i}"));
            var codes = Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => store.RedeemCodeAsync($"c{i}"))));
            var marks = Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => store.TryMarkRefreshTokenRedeemedAsync($"r{i}"))));
            Assert.Equal(1, (await codes).Count(r => r is not null));
            Assert.Equal(1, (await marks).Count(r => r));
        }
    }

    [Fact]
    public async Task Revoked_or_expired_refresh_token_cannot_be_marked_redeemed()
    {
        var store = NewStore();
        await store.SaveRefreshTokenAsync(Refresh("r1", "fam"));
        await store.RevokeFamilyAsync("fam");
        Assert.False(await store.TryMarkRefreshTokenRedeemedAsync("r1"));

        // A token saved into an already revoked family is born revoked.
        await store.SaveRefreshTokenAsync(Refresh("r2", "fam"));
        Assert.True((await store.GetRefreshTokenAsync("r2"))!.Revoked);
        Assert.False(await store.TryMarkRefreshTokenRedeemedAsync("r2"));

        await store.SaveRefreshTokenAsync(Refresh("r3", "other"));
        _time.Advance(TimeSpan.FromDays(31));
        Assert.False(await store.TryMarkRefreshTokenRedeemedAsync("r3"));
    }

    [Fact]
    public async Task Refresh_mark_redeemed_once()
    {
        var store = NewStore();
        await store.SaveRefreshTokenAsync(Refresh("r1"));
        Assert.True(await store.TryMarkRefreshTokenRedeemedAsync("r1"));
        Assert.False(await store.TryMarkRefreshTokenRedeemedAsync("r1"));
        Assert.True((await store.GetRefreshTokenAsync("r1"))!.Redeemed);

        await store.SaveRefreshTokenAsync(Refresh("r2"));
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => store.TryMarkRefreshTokenRedeemedAsync("r2"))));
        Assert.Equal(1, results.Count(r => r));
    }

    [Fact]
    public async Task Revoked_family_stays_revoked_for_60_days()
    {
        var store = NewStore();
        await store.SaveRefreshTokenAsync(Refresh("r1", "fam"));
        Assert.False(await store.IsFamilyRevokedAsync("fam"));

        await store.RevokeFamilyAsync("fam");
        Assert.True((await store.GetRefreshTokenAsync("r1"))!.Revoked);

        _time.Advance(TimeSpan.FromDays(59));
        Assert.True(await store.IsFamilyRevokedAsync("fam"));

        _time.Advance(TimeSpan.FromDays(2));
        Assert.True((await store.SweepAsync()).Expired > 0);
        Assert.False(await store.IsFamilyRevokedAsync("fam"));
        Assert.Null(await store.GetRefreshTokenAsync("r1"));
    }

    [Fact]
    public async Task Sweep_removes_expired_codes_and_refresh_tokens_only()
    {
        var store = NewStore();
        await store.SaveCodeAsync(Code("c-old"));
        await store.SaveRefreshTokenAsync(Refresh("r-old"));
        _time.Advance(TimeSpan.FromDays(31));
        await store.SaveCodeAsync(Code("c-new"));
        await store.SaveRefreshTokenAsync(Refresh("r-new"));

        Assert.Equal(new SweepResult(2, 0), await store.SweepAsync());
        Assert.NotNull(await store.RedeemCodeAsync("c-new"));
        Assert.NotNull(await store.GetRefreshTokenAsync("r-new"));
        Assert.Null(await store.GetRefreshTokenAsync("r-old"));
    }

    // ---- sweeping registrations ----

    private Task<ClientRegistration> RegisterAsync(SqliteOAuthStore store, string id) =>
        store.CreateRegistrationAsync(new ClientRegistration { ClientId = id, ClientName = "Claude", RedirectUris = ["https://claude.ai/cb"] });

    private Consent ConsentFor(string clientId) =>
        new() { UserId = "u1", ClientId = clientId, ClientName = "Claude", Scope = "mcp", FamilyId = "f1", CreatedAt = _time.GetUtcNow(), LastUsedAt = _time.GetUtcNow() };

    [Fact]
    public async Task A_registration_never_used_goes_a_day_after_it_was_made()
    {
        var store = NewStore();
        await RegisterAsync(store, "c1");

        _time.Advance(SqliteOAuthStore.UnusedRegistrationRetention - TimeSpan.FromMinutes(1));
        Assert.Equal(new SweepResult(0, 0), await store.SweepAsync());
        Assert.NotNull(await store.GetRegistrationAsync("c1"));

        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(new SweepResult(0, 1), await store.SweepAsync());
        Assert.Null(await store.GetRegistrationAsync("c1"));
    }

    [Fact]
    public async Task A_used_registration_goes_30_days_after_its_last_use()
    {
        var store = NewStore();
        await RegisterAsync(store, "c1");
        _time.Advance(TimeSpan.FromDays(10));
        await store.TouchRegistrationAsync("c1");

        _time.Advance(TimeSpan.FromDays(30) - TimeSpan.FromMinutes(1));
        Assert.Equal(new SweepResult(0, 0), await store.SweepAsync());
        Assert.NotNull(await store.GetRegistrationAsync("c1"));

        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(new SweepResult(0, 1), await store.SweepAsync());
        Assert.Null(await store.GetRegistrationAsync("c1"));
    }

    [Fact]
    public async Task A_registration_with_a_standing_consent_is_never_swept()
    {
        var store = NewStore();
        await RegisterAsync(store, "c1");
        await RegisterAsync(store, "c2");
        await store.TouchRegistrationAsync("c2");
        await store.UpsertConsentAsync(ConsentFor("c1"));
        await store.UpsertConsentAsync(ConsentFor("c2"));

        _time.Advance(TimeSpan.FromDays(400));
        Assert.Equal(new SweepResult(0, 0), await store.SweepAsync());
        Assert.NotNull(await store.GetRegistrationAsync("c1"));
        Assert.NotNull(await store.GetRegistrationAsync("c2"));

        // Once the owner withdraws it, the registration is only kept as long as any other.
        await store.DeleteConsentAsync("u1", "c1");
        Assert.Equal(new SweepResult(0, 1), await store.SweepAsync());
        Assert.Null(await store.GetRegistrationAsync("c1"));
        Assert.NotNull(await store.GetRegistrationAsync("c2"));
    }

    [Fact]
    public async Task A_registration_stays_while_a_refresh_token_or_code_points_at_it_even_a_revoked_one()
    {
        var store = NewStore();
        await RegisterAsync(store, "c1");
        await RegisterAsync(store, "c2");
        var token = Refresh("r1");
        token.ExpiresAt = _time.GetUtcNow().AddDays(45);
        await store.SaveRefreshTokenAsync(token);
        await store.RevokeFamilyAsync("f1");
        var code = Code("k1");
        code.ClientId = "c2";
        code.ExpiresAt = _time.GetUtcNow().AddDays(45);
        await store.SaveCodeAsync(code);

        _time.Advance(TimeSpan.FromDays(40));
        Assert.Equal(new SweepResult(0, 0), await store.SweepAsync());
        Assert.NotNull(await store.GetRegistrationAsync("c1"));
        Assert.NotNull(await store.GetRegistrationAsync("c2"));

        // The same sweep that removes the expired token and code removes the registrations they kept.
        _time.Advance(TimeSpan.FromDays(10));
        Assert.Equal(new SweepResult(2, 2), await store.SweepAsync());
        Assert.Null(await store.GetRegistrationAsync("c1"));
        Assert.Null(await store.GetRegistrationAsync("c2"));
    }

    // ---- the cap on registrations never used ----

    [Fact]
    public async Task A_registration_past_the_cap_evicts_the_oldest_never_used_and_is_itself_stored()
    {
        var store = new SqliteOAuthStore(_path, _time) { MaxUnusedRegistrations = 3 };
        foreach (var id in new[] { "c1", "c2", "c3" })
        {
            await RegisterAsync(store, id);
            _time.Advance(TimeSpan.FromSeconds(1));
        }
        Assert.NotNull(await store.GetRegistrationAsync("c1"));

        await RegisterAsync(store, "c4");
        Assert.Null(await store.GetRegistrationAsync("c1"));
        foreach (var id in new[] { "c2", "c3", "c4" }) Assert.NotNull(await store.GetRegistrationAsync(id));

        // Registered in the same millisecond, the one stored first goes first.
        foreach (var id in new[] { "c5", "c6", "c7" }) await RegisterAsync(store, id);
        foreach (var id in new[] { "c2", "c3", "c4" }) Assert.Null(await store.GetRegistrationAsync(id));
        foreach (var id in new[] { "c5", "c6", "c7" }) Assert.NotNull(await store.GetRegistrationAsync(id));
    }

    [Fact]
    public async Task The_cap_never_evicts_a_registration_that_was_used_or_that_a_consent_code_or_token_points_at()
    {
        var store = new SqliteOAuthStore(_path, _time) { MaxUnusedRegistrations = 3 };
        // The four oldest: one used, and three never used that a consent, a code and a refresh token point at.
        await RegisterAsync(store, "used");
        await store.TouchRegistrationAsync("used");
        await RegisterAsync(store, "consented");
        await store.UpsertConsentAsync(ConsentFor("consented"));
        await RegisterAsync(store, "coded");
        var code = Code("k1");
        code.ClientId = "coded";
        await store.SaveCodeAsync(code);
        await RegisterAsync(store, "tokened");
        var token = Refresh("r1");
        token.ClientId = "tokened";
        await store.SaveRefreshTokenAsync(token);
        _time.Advance(TimeSpan.FromSeconds(1));

        // At the cap with nothing that may go: the new one is stored all the same.
        await RegisterAsync(store, "n1");
        _time.Advance(TimeSpan.FromSeconds(1));
        await RegisterAsync(store, "n2");
        _time.Advance(TimeSpan.FromSeconds(1));
        await RegisterAsync(store, "n3");

        foreach (var id in new[] { "used", "consented", "coded", "tokened", "n3" }) Assert.NotNull(await store.GetRegistrationAsync(id));
        foreach (var id in new[] { "n1", "n2" }) Assert.Null(await store.GetRegistrationAsync(id));
    }

    [Fact]
    public void A_thousand_never_used_registrations_are_kept() =>
        Assert.Equal(1000, NewStore().MaxUnusedRegistrations);

    [Fact]
    public async Task A_consent_stands_for_the_scope_it_was_given_for_and_no_other()
    {
        var store = NewStore();
        await store.UpsertConsentAsync(ConsentFor("c1"));

        var wider = Code("k-wider");
        wider.Scope = "mcp admin";
        Assert.False(await store.IssueCodeUnderConsentAsync(wider, "c1"));
        Assert.Null(await store.RedeemCodeAsync("k-wider"));

        Assert.True(await store.IssueCodeUnderConsentAsync(Code("k-same"), "c1"));
        Assert.Equal("f1", (await store.RedeemCodeAsync("k-same"))!.FamilyId);
    }

    [Fact]
    public async Task Signing_key_first_writer_wins()
    {
        var store = NewStore();
        Assert.Null(await store.GetSigningKeyAsync());
        var first = await store.SaveSigningKeyIfAbsentAsync(new SigningKey { KeyId = "k1", ProtectedPrivateKey = "p1" });
        var second = await store.SaveSigningKeyIfAbsentAsync(new SigningKey { KeyId = "k2", ProtectedPrivateKey = "p2" });
        Assert.Equal("k1", first.KeyId);
        Assert.Equal("k1", second.KeyId);
        Assert.Equal("p1", (await store.GetSigningKeyAsync())!.ProtectedPrivateKey);
    }

    [Fact]
    public async Task Client_and_consent_round_trip_and_delete()
    {
        var store = NewStore();
        var created = await store.CreateRegistrationAsync(new ClientRegistration { ClientId = "c1", ClientName = "Claude", RedirectUris = ["https://claude.ai/cb"] });
        Assert.Equal(_time.GetUtcNow(), created.CreatedAt);
        Assert.Null((await store.GetRegistrationAsync("c1"))!.LastUsedAt);
        _time.Advance(TimeSpan.FromHours(1));
        await store.TouchRegistrationAsync("c1");
        Assert.Equal(_time.GetUtcNow(), (await store.GetRegistrationAsync("c1"))!.LastUsedAt);
        Assert.Null(await store.GetRegistrationAsync("nope"));

        await store.UpsertConsentAsync(new Consent { UserId = "u1", ClientId = "c1", ClientName = "Claude", Scope = "mcp", FamilyId = "f1", LastUsedAt = _time.GetUtcNow() });
        await store.UpsertConsentAsync(new Consent { UserId = "u1", ClientId = "c1", ClientName = "Claude", Scope = "mcp", FamilyId = "f2", LastUsedAt = _time.GetUtcNow() });
        await store.UpsertConsentAsync(new Consent { UserId = "u2", ClientId = "c1", ClientName = "Claude", Scope = "mcp", FamilyId = "f3", LastUsedAt = _time.GetUtcNow() });
        Assert.Equal("f2", (await store.GetConsentAsync("u1", "c1"))!.FamilyId);
        Assert.Single(await store.ListConsentsAsync("u1"));
        await store.DeleteConsentAsync("u1", "c1");
        Assert.Null(await store.GetConsentAsync("u1", "c1"));
        Assert.Empty(await store.ListConsentsAsync("u1"));
    }

    private long UserVersion()
    {
        using var conn = new SqliteConnection($"Data Source={_path}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA user_version";
        return (long)cmd.ExecuteScalar()!;
    }

    [Fact]
    public void A_new_database_is_schema_version_2()
    {
        NewStore();
        Assert.Equal(2, UserVersion());
        Assert.Equal(2, SqliteOAuthStore.SchemaVersion);
        NewStore(); // reopening leaves it alone
        Assert.Equal(2, UserVersion());
    }

    /// <summary>The schema as version 1 created it, with one of everything in it.</summary>
    private void CreatePopulatedVersion1Database()
    {
        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var later = _time.GetUtcNow().AddDays(20).ToUnixTimeMilliseconds();
        var soon = _time.GetUtcNow().AddMinutes(4).ToUnixTimeMilliseconds();
        using var conn = new SqliteConnection($"Data Source={_path}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            CREATE TABLE clients (
                client_id TEXT PRIMARY KEY, client_name TEXT NOT NULL, redirect_uris TEXT NOT NULL,
                client_uri TEXT, logo_uri TEXT, software_id TEXT, software_version TEXT, registered_from TEXT,
                created_at INTEGER NOT NULL, last_used_at INTEGER, disabled INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE codes (
                code_hash TEXT PRIMARY KEY,
                client_id TEXT NOT NULL, redirect_uri TEXT NOT NULL, code_challenge TEXT NOT NULL,
                scope TEXT NOT NULL, resource TEXT,
                subject TEXT NOT NULL, email TEXT NOT NULL, name TEXT NOT NULL,
                expires_at INTEGER NOT NULL, redeemed INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE refresh_tokens (
                token_hash TEXT PRIMARY KEY,
                client_id TEXT NOT NULL, family_id TEXT NOT NULL, scope TEXT NOT NULL,
                subject TEXT NOT NULL, email TEXT NOT NULL, name TEXT NOT NULL,
                expires_at INTEGER NOT NULL, redeemed INTEGER NOT NULL DEFAULT 0, revoked INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX ix_refresh_family ON refresh_tokens (family_id);
            CREATE TABLE revoked_families (family_id TEXT PRIMARY KEY, revoked_at INTEGER NOT NULL);
            CREATE TABLE consents (
                user_id TEXT NOT NULL, client_id TEXT NOT NULL,
                client_name TEXT NOT NULL, client_uri TEXT, scope TEXT NOT NULL, family_id TEXT NOT NULL,
                last_used_at INTEGER NOT NULL, created_at INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (user_id, client_id)
            );
            CREATE TABLE signing_key (id INTEGER PRIMARY KEY CHECK (id = 1), key_id TEXT NOT NULL, protected_private_key TEXT NOT NULL);
            INSERT INTO clients VALUES ('c1', 'Claude', '["https://claude.ai/cb"]', NULL, NULL, NULL, NULL, '203.0.113.7 test', {now}, NULL, 0);
            INSERT INTO codes VALUES ('legacy-code', 'c1', 'https://claude.ai/cb', 'challenge', 'mcp', NULL, 'u1', 'a@b.c', 'A', {soon}, 0);
            INSERT INTO refresh_tokens VALUES ('{TokenIssuer.Hash(LiveToken)}', 'c1', 'f-live', 'mcp', 'u1', 'a@b.c', 'A', {later}, 0, 0);
            INSERT INTO refresh_tokens VALUES ('r-flagged', 'c3', 'f-flagged', 'mcp', 'u1', 'a@b.c', 'A', {later}, 0, 1);
            INSERT INTO revoked_families VALUES ('f-tombstoned', {now});
            INSERT INTO consents VALUES ('u1', 'c1', 'Claude', NULL, 'mcp', 'f-live', {now}, {now});
            INSERT INTO consents VALUES ('u1', 'c2', 'Old', NULL, 'mcp', 'f-tombstoned', {now}, {now});
            INSERT INTO consents VALUES ('u1', 'c3', 'Older', NULL, 'mcp', 'f-flagged', {now}, {now});
            INSERT INTO signing_key VALUES (1, 'k1', 'p1');
            PRAGMA user_version = 1;
            """;
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public async Task A_populated_version_1_database_migrates_to_version_2()
    {
        CreatePopulatedVersion1Database();
        SqliteConnection.ClearAllPools();
        Assert.Equal(1, UserVersion());

        var store = NewStore();

        Assert.Equal(2, UserVersion());
        // A code from before codes knew their family cannot be traced to a consent: it is spent.
        Assert.Null(await store.RedeemCodeAsync("legacy-code"));
        // Consents of families with revocation evidence (a tombstone, or a revoked token) are withdrawn.
        Assert.Equal(["c1"], (await store.ListConsentsAsync("u1")).Select(c => c.ClientId));
        // Everything else is kept: the registration, the live grant, the signing key.
        Assert.Equal("Claude", (await store.GetRegistrationAsync("c1"))!.ClientName);
        Assert.Equal("k1", (await store.GetSigningKeyAsync())!.KeyId);
        var settings = new Settings { SignIn = SignInMode.Google, AllowedGoogleEmailsValue = "a@b.c" };
        var client = Client.Registered(new ClientRegistration { ClientId = "c1", ClientName = "Claude", RedirectUris = ["https://claude.ai/cb"] });
        Assert.IsType<GrantIssued>(await new GrantLedger(store, _time, settings).RotateAsync(LiveToken, client));

        NewStore(); // reopening leaves it alone
        Assert.Equal(2, UserVersion());
    }

    [Fact]
    public async Task A_populated_version_1_database_keeps_working_with_new_codes_after_the_migration()
    {
        CreatePopulatedVersion1Database();
        SqliteConnection.ClearAllPools();
        var store = NewStore();
        var settings = new Settings { SignIn = SignInMode.Google, AllowedGoogleEmailsValue = "a@b.c" };
        var client = Client.Registered(new ClientRegistration { ClientId = "c1", ClientName = "Claude", RedirectUris = ["https://claude.ai/cb"] });
        var user = new OAuthUser { Subject = "u1", Email = "a@b.c", Name = "A" };
        const string verifier = "verifier-0123456789-0123456789-0123456789-0123456789";
        var challenge = Microsoft.IdentityModel.Tokens.Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var ledger = new GrantLedger(store, _time, settings);

        var code = await ledger.AuthorizeAsync(user, client, new CodeRequest("https://claude.ai/cb", challenge, "mcp", null));

        Assert.NotNull(code);
        var issued = Assert.IsType<GrantIssued>(await ledger.ExchangeAsync(code, verifier, "https://claude.ai/cb", client));
        Assert.Equal("f-live", (await store.GetRefreshTokenAsync(TokenIssuer.Hash(issued.RefreshToken)))!.FamilyId);
    }

    /// <summary>The refresh token whose hash the version 1 database holds as its live grant.</summary>
    private const string LiveToken = "synthetic-live-refresh-token";

    [Fact]
    public async Task A_database_from_before_the_version_marker_is_upgraded_to_the_current_version()
    {
        // A development database: user_version 0 and a consents table without created_at.
        using (var conn = new SqliteConnection($"Data Source={_path}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE consents (
                    user_id TEXT NOT NULL, client_id TEXT NOT NULL,
                    client_name TEXT NOT NULL, client_uri TEXT, scope TEXT NOT NULL, family_id TEXT NOT NULL,
                    last_used_at INTEGER NOT NULL,
                    PRIMARY KEY (user_id, client_id)
                );
                INSERT INTO consents VALUES ('u1', 'c1', 'Claude', NULL, 'mcp', 'f1', 1000);
                """;
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
        Assert.Equal(0, UserVersion());

        var store = NewStore();
        Assert.Equal(SqliteOAuthStore.SchemaVersion, UserVersion());
        var consent = await store.GetConsentAsync("u1", "c1");
        Assert.Equal("f1", consent!.FamilyId);
        Assert.Equal(0, consent.CreatedAt.ToUnixTimeMilliseconds());
    }

    [Fact]
    public async Task Store_survives_reopen()
    {
        var first = NewStore();
        await first.CreateRegistrationAsync(new ClientRegistration { ClientId = "c1", ClientName = "Claude", RedirectUris = ["https://claude.ai/cb"] });
        await first.UpsertConsentAsync(new Consent { UserId = "u1", ClientId = "c1", ClientName = "Claude", Scope = "mcp", FamilyId = "f1", LastUsedAt = _time.GetUtcNow() });
        SqliteConnection.ClearAllPools();

        var second = NewStore();
        var client = await second.GetRegistrationAsync("c1");
        Assert.Equal("Claude", client!.ClientName);
        Assert.Equal(["https://claude.ai/cb"], client.RedirectUris);
        Assert.Equal("f1", (await second.GetConsentAsync("u1", "c1"))!.FamilyId);
    }

    [Fact]
    public async Task Nothing_is_stored_in_the_clear()
    {
        var store = NewStore();
        var hash = Hash("SECRET-VALUE");
        await store.SaveCodeAsync(Code(hash));
        await store.SaveRefreshTokenAsync(Refresh(hash));
        SqliteConnection.ClearAllPools();

        var bytes = await File.ReadAllBytesAsync(_path);
        Assert.False(bytes.AsSpan().IndexOf("SECRET-VALUE"u8) >= 0);
        Assert.True(bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(hash)) >= 0);
    }

    [Fact]
    public void Models_do_not_print_secrets()
    {
        var key = new SigningKey { KeyId = "k", ProtectedPrivateKey = "PRIVATE-MATERIAL" };
        Assert.DoesNotContain("PRIVATE-MATERIAL", key.ToString());
        Assert.DoesNotContain("SECRET", new RefreshToken { TokenHash = "SECRET-HASH" }.ToString());
    }
}

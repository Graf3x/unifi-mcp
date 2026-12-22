using System.Collections.Concurrent;
using System.Text.Json;

namespace UnifiMcp;

/// <summary>What the server learnt at startup: the console's reading, if any, and the document chosen from it.</summary>
/// <param name="Reading">The one startup read of /v1/info; null when the host was built without one (tests).</param>
public sealed record StartupDocument(ConsoleReading? Reading, DocumentMatch Match);

/// <summary>
/// The console's version, and which API document fits it. The tool list and the write tools are built once, from the
/// document chosen at startup (<see cref="Boot"/>). After that every answer to /v1/info, whichever tool asked for it
/// (get_info through call_read_operation too), updates <see cref="Last"/>, and describe_operation, search_operations and
/// call_read_operation follow the document that fits it (<see cref="Current"/>, which <see cref="ConsoleOperations"/>
/// reads). When that is no longer the startup document, the tool list needs a restart, and the version lines say so.
/// </summary>
public sealed class ConsoleVersion
{
    /// <summary>The startup read's limit: one try, never retried, and never a reason not to start.</summary>
    public static readonly TimeSpan StartupLimit = TimeSpan.FromSeconds(5);

    private readonly UnifiClient _client;
    private readonly BundledDocuments _documents;
    private readonly string _setting;
    private readonly ILogger<ConsoleVersion> _log;
    private readonly ConcurrentDictionary<string, bool> _warned = new(StringComparer.Ordinal);

    /// <summary>The most distinct warnings logged, and remembered, in the life of the process.</summary>
    internal const int MaxWarnings = 16;

    public ConsoleVersion(UnifiClient client, BundledDocuments documents, StartupDocument startup, ILogger<ConsoleVersion> log)
    {
        _client = client;
        _documents = documents;
        _setting = client.Settings.ApiDocument;
        _log = log;
        Boot = startup.Match;
        if (startup.Reading is { Read: true } read) Last = read;
        client.InfoAnswered += r => Observe(r);
    }

    /// <summary>The document chosen at startup, which the tool list and the write tools were built from.</summary>
    public DocumentMatch Boot { get; }

    /// <summary>The last good reading, startup's included, or null before any. A failed read leaves it in place.</summary>
    public ConsoleReading? Last { get; private set; }

    /// <summary>
    /// The document for the console as last read; <see cref="Boot"/> before any reading. What describe, search and
    /// call_read_operation go by, through <see cref="ConsoleOperations"/>.
    /// </summary>
    public DocumentMatch Current => Last is null ? Boot : _documents.Match(Last, _setting);

    /// <summary>
    /// The one read at startup, before the host is built: GET /v1/info over a transport of its own (the same pin and
    /// handler, but its own turns and a <see cref="StartupLimit"/> deadline), disposed after. It never throws: any failure
    /// is a reading that says why, and the server starts on the default document.
    /// </summary>
    /// <param name="handler">Tests only: stands in for the console, as <see cref="ConsoleTransport"/>'s does.</param>
    /// <param name="limit">Tests only: in place of <see cref="StartupLimit"/>.</param>
    public static async Task<ConsoleReading> ReadAtStartupAsync(Settings settings, HttpMessageHandler? handler = null, TimeSpan? limit = null,
        CancellationToken ct = default)
    {
        if (settings.Missing().Count > 0) return ConsoleReading.NoAnswer("the server is not configured yet, so it did not ask");
        try
        {
            using var transport = new ConsoleTransport(settings, handler, limit ?? StartupLimit);
            var response = await new UnifiClient(settings, transport).SendAsync(HttpMethod.Get, "/v1/info", null, ct);
            return Parse(response);
        }
        catch (Exception e) when (e is UnifiError or UnifiNotConfigured)
        {
            return ConsoleReading.NoAnswer(e.Message);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            return ConsoleReading.NoAnswer($"the startup read failed ({e.GetType().Name})");
        }
    }

    /// <summary>
    /// Reads /v1/info. Any answer is one reading; a request that gets no answer (certificate, timeout, unreachable)
    /// throws <see cref="UnifiError"/>, as every read does.
    /// </summary>
    public async Task<ConsoleReading> ReadAsync(CancellationToken ct)
    {
        // The client tells Observe as well, which keeps Last and logs the warnings.
        var response = await _client.SendAsync(HttpMethod.Get, "/v1/info", null, ct);
        return Annotate(Parse(response));
    }

    /// <summary>One answer to /v1/info, from any caller: kept when it is a reading, and its warnings logged once each.</summary>
    private void Observe(UnifiResponse response)
    {
        var reading = Annotate(Parse(response));
        if (!reading.Read) return;
        Last = reading;
        // A warning carries the console's version, so a console that reports another on every read would grow the set, and
        // the log, without end: past MaxWarnings nothing more is remembered or logged. The answers still carry each one.
        if (reading.Warning is { } warning && _warned.Count < MaxWarnings && _warned.TryAdd(warning, true)) _log.LogWarning("{Warning}", warning);
    }

    /// <summary>The reading an answer makes, with no warning yet.</summary>
    public static ConsoleReading Parse(UnifiResponse r)
    {
        if (r.Status is 401 or 403) return new(r.Status, null, null, $"The console refused the key ({r.Status}).");
        if (!r.Ok) return new(r.Status, null, null, $"The console answered {r.Status} to /v1/info.");
        JsonElement root;
        try { root = JsonDocument.Parse(r.Body).RootElement; }
        catch (JsonException) { return new(r.Status, null, null, "The console's answer to /v1/info was not JSON."); }
        var version = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("applicationVersion", out var v)
                      && v.ValueKind == JsonValueKind.String && OneLine(v.GetString()) is { } text && !string.IsNullOrWhiteSpace(text)
            ? text
            : null;
        return new(r.Status, version, null, null);
    }

    /// <summary>The most of the console's version that is kept; a version is far shorter.</summary>
    internal const int MaxVersion = 40;

    /// <summary>
    /// The version as the console wrote it, less what could end a log line (<see cref="LogText.Clean"/>) and cut to
    /// <see cref="MaxVersion"/> characters: it is the console's own text, and it goes into the log, the warnings and the
    /// answers from here.
    /// </summary>
    private static string? OneLine(string? version)
    {
        var text = LogText.Clean(version);
        return text is { Length: > MaxVersion } ? ViewText.Prefix(text, MaxVersion) + "…" : text;
    }

    /// <summary>The reading with its warnings: the match's own, and whether the write tools were chosen for another document.</summary>
    private ConsoleReading Annotate(ConsoleReading reading)
    {
        if (!reading.Read) return reading;
        var match = _documents.Match(reading, _setting);
        var warnings = new[] { match.Warning, Restart(match) }.OfType<string>().ToList();
        return reading with { Warning = warnings.Count == 0 ? null : string.Join(" ", warnings) };
    }

    // Only a version that was read moves the document: an unreadable one falls back to the default, which is no upgrade.
    private string? Restart(DocumentMatch match) =>
        match.Document == Boot.Document || match.Kind is MatchKind.Unreadable or MatchKind.NotRead ? null
        : $"The console now runs UniFi Network {match.Console}, which API document {match.Document.Version} fits. describe_operation, "
          + $"search_operations and call_read_operation follow it already, but "
          + (NetworkVersion.Parse(match.Document.Version) > NetworkVersion.Parse(Boot.Document.Version)
              ? $"the write tools were chosen at startup from {Boot.Document.Version}: restart the server to pick up new write tools."
              : $"the tool list was built at startup from {Boot.Document.Version}, a newer document: restart the server to rebuild it for this console.");

    /// <summary>The server's, the API document's and the console's versions as markdown list items; null is not read yet.</summary>
    public IEnumerable<string> Lines(ConsoleReading? reading)
    {
        yield return $"- Server: unifi-mcp {Versions.Server}";
        var match = reading is { Read: true } ? _documents.Match(reading, _setting) : Current;
        yield return $"- API document: UniFi Network API {match.Document.Version} ({match.Document.SourceText}), {match.How}";
        var documents = _documents.Documents;
        yield return $"- Bundled documents: {documents.Count}, from {documents[0].Version} to {documents[^1].Version}"
                     + (_setting == BundledDocuments.Auto ? "" : $" (UNIFI_API_DOCUMENT={_setting})");
        foreach (var line in ConsoleLines(reading is { Read: true } ? Annotate(reading) : reading)) yield return line;
    }

    /// <summary>The console's line alone, with a Warn line when its version needs one.</summary>
    public IEnumerable<string> ConsoleLines(ConsoleReading? reading)
    {
        yield return reading switch
        {
            null => "- Console: not read yet (unifi_status reads it)",
            { Read: false } => $"- Console: could not read it: {reading.Failure}",
            { Version: null } => "- Console: UniFi Network (version not reported)",
            _ => $"- Console: UniFi Network {reading.Version}",
        };
        if (reading?.Warning is { } warning) yield return $"- Warn: {warning}";
    }
}

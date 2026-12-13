namespace UnifiMcp;

/// <summary>
/// The data of the who_is_on_network_faq view: the rows the text's tables are written from, each with its network and
/// the device it connects through. <see cref="View"/> is <c>clients</c> or <c>message</c>. <see cref="Total"/> and each
/// group's <see cref="NetworkGroup.Count"/> count every client, not only the rows this copy holds, and
/// <see cref="NetworkTotal"/> every network. <see cref="UnmatchedLabel"/> is what the text calls the clients in no
/// network ("No matching network" or "Network unknown"), decided here so the page holds no rule about it.
/// <see cref="Partial"/> is true when the clients list was cut at this server's limit: then every count is a lower bound.
/// </summary>
internal sealed record ClientsView(string View, string? SiteId, string BuiltAt, long Seq, ClientsQuery Query, string? Network = null,
    IReadOnlyList<NetworkGroup>? Networks = null, IReadOnlyList<ClientRow>? Clients = null, int Total = 0,
    IReadOnlyList<string>? Notes = null, string? Message = null, int? NetworkTotal = null, int? Unmatched = null,
    string? UnmatchedLabel = null, int? UnknownSubnets = null, bool? Partial = null);

/// <summary>The arguments the answer was made for, with the site as the UUID it resolved to.</summary>
internal sealed record ClientsQuery(string? Network, string? SiteId);

/// <summary>A network's heading. <see cref="Known"/> is false when its details could not be read: subnet unknown, no rows.</summary>
internal sealed record NetworkGroup(string Name, int Vlan, bool Known, int Count);

/// <summary>
/// One connected client. <see cref="Network"/> and <see cref="Vlan"/> are null for a client in no network that was read.
/// In the view's copy <see cref="Mac"/> is a canonical MAC and <see cref="Id"/> a UUID, or absent: they are the only
/// fields the page may put into a message.
/// </summary>
internal sealed record ClientRow(string Name, string? Id, string? Ip, string? Mac, string Type, string? Network, int? Vlan, string? Via);

internal static class ClientsReading
{
    public const int MaxNotes = 5;
    private const int TypeLength = 16;

    /// <summary>
    /// The view's copy of a row: names clipped, the MAC in canonical form or dropped when it is not one, and the type in
    /// plain words. The text keeps the row as the console wrote it.
    /// </summary>
    public static ClientRow ForView(ClientRow r, int names) => r with
    {
        Name = ViewText.Clip(r.Name, names), Ip = Blank(ViewText.Clip(r.Ip, ViewText.Name)), Mac = PathReading.NormalizeMac(r.Mac),
        Type = TypeWord(r.Type), Network = ViewText.Clip(r.Network, names), Via = Blank(ViewText.Clip(r.Via, names)),
    };

    // The client path view's words for a connection. A type this server does not know shows as the console wrote it.
    private static string TypeWord(string type) =>
        type switch { "WIRED" => "Wired", "WIRELESS" => "Wi-Fi", "TELEPORT" => "Teleport", _ => ViewText.Clip(type, TypeLength) };

    private static string? Blank(string? text) => string.IsNullOrEmpty(text) ? null : text;

    /// <summary>
    /// The clients screen under <paramref name="caps"/>: the first rows in the text's order, and the networks with the
    /// most clients in the order the text lists them. What was left out is said in the first note and, through
    /// <see cref="ViewPayload.Narrowing"/>, at the head of the text. When the list was cut short (<see cref="ClientsView.Partial"/>)
    /// the first note says so, and stays first.
    /// </summary>
    public static ViewPayload Fit(ClientsView screen, IReadOnlyList<NetworkGroup> groups, IReadOnlyList<ClientRow> rows,
        IReadOnlyList<string> notes, bool oneNetwork, ViewCaps caps)
    {
        var names = caps.ClientNames;
        var partial = screen.Partial == true;
        var taken = rows.Take(caps.Clients).ToList();
        var kept = groups.Count <= caps.Networks ? groups
            : groups.Select((g, i) => (g, i)).OrderByDescending(x => x.g.Count).Take(caps.Networks).OrderBy(x => x.i).Select(x => x.g).ToList();
        var parts = new List<string>();
        if (taken.Count < rows.Count)
            parts.Add($"This view has {taken.Count} of {(partial ? $"the {rows.Count} clients read" : $"{rows.Count} clients")}. "
                      + (oneNetwork ? "Ask about one client by its IP or MAC to see it." : "Ask for one network to see the rest."));
        if (kept.Count < groups.Count)
            parts.Add($"This view has {kept.Count} of {groups.Count} networks, the ones with the most clients. Ask for one network to see it.");
        if (names < ViewText.Name && (taken.Any(r => r.Name.Length > names || r.Network?.Length > names || r.Via?.Length > names) || kept.Any(g => g.Name.Length > names)))
            parts.Add($"The view cuts names to {names} characters; this text has them in full.");
        var narrowing = parts.Count == 0 ? null : string.Join(" ", parts);

        var lead = partial && notes.Count > 0 ? 1 : 0;
        var all = (narrowing is null ? notes : notes.Take(lead).Append(narrowing).Concat(notes.Skip(lead))).ToList();
        var shown = all.Count <= MaxNotes ? all : [.. all.Take(MaxNotes - 1), ViewText.MoreNotes(all.Count - (MaxNotes - 1))];
        var model = screen with
        {
            Networks = kept.Select(g => g with { Name = ViewText.Clip(g.Name, names) }).ToList(),
            Clients = taken.Select(r => ForView(r, names)).ToList(), Total = rows.Count, NetworkTotal = groups.Count,
            UnknownSubnets = groups.Count(g => !g.Known) is > 0 and var unknown ? unknown : null,
            Notes = shown.Count == 0 ? null : shown.Select(n => ViewText.Clip(n, ViewText.Note)).ToList(),
        };
        return new(model, narrowing, caps with { Clients = taken.Count, Networks = kept.Count });
    }
}

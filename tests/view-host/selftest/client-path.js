/* The client path resource, exercised through the same sandbox and host messages as device diagnostics. */
(function (S) {
  "use strict";
  var offers = { serverTools: true, message: true, updateModelContext: true, fullscreen: true, inline: true };
  function options(sample, full) {
    return { sample: sample, flags: Object.assign({}, offers, { startfull: !!full, max600: !full, phone: true }), width: 320 };
  }
  function calls(t) { return t.fromView("tools/call").map(function (m) { return m.params; }); }
  function sent(t) { return t.fromView("ui/message").concat(t.fromView("ui/update-model-context")); }

  function portRead(t) { return t.text("#detail dd") !== null && t.$$("#detail dd").some(function (d) { return d.textContent === "37"; }); }
  function facts(t) { return Object.fromEntries(t.$$("#detail dt").map(function (dt) { return [dt.textContent, dt.nextElementSibling.textContent]; })); }
  function style(t, node) { return t.frame.contentWindow.getComputedStyle(node); }
  function result(model) { return { _meta: { "unifi-network/view":model }, content:[{ type:"text", text:"Unrelated long answer" }] }; }
  ["wired", "second-site"].forEach(function (sample) {
    S.scenario("H25 port facts from the selected site: " + sample, options(sample, true), async function (t) {
      var m = t.sample.results[sample], port = t.button("Show port 7");
      t.equal(sent(t).length, 0, "nothing sent on mount");
      t.tap(port);
      await t.until(function () { return portRead(t); }, "the port answer");
      t.equal(calls(t), [{ name: "device_diagnostics_faq", arguments: { siteId: m.query.siteId, device: m.hops[0].mac.toLowerCase().replace(/-/g, ":"), port: 7 } }], "one scoped drill-in");
      var fields = facts(t);
      t.equal(fields.Speed, "2.5 GbE", "same speed units as the path");
      t.equal([fields["Receive errors"], fields["Send errors"], fields["Link downs"], fields["PoE"], fields["Connected"], fields["Flags"]],
        ["3", "5", "2", "4 W", "2", "errors"], "labelled port facts");
      t.check(t.text("#detail").includes("Desk jack") && t.text("#detail").includes("Check the cable"), "port name and note");
      t.check(t.text("#detail .stamp").startsWith("As of ") && t.text("header .stamp").startsWith("As of "), "both observations dated");
      t.check(t.text("#status").includes("Port 7 on " + m.hops[0].name), "selection announced");
      t.check(JSON.stringify(sent(t)).includes("port 7"), "context identifies port");
      t.check(!JSON.stringify(sent(t)).includes(m.hops[0].name), "hop name stays in the page");
    });
  });
  ["wrong-device", "wrong-port", "wrong-site"].forEach(function (sample) {
    S.scenario("H25 rejects " + sample, options(sample, true), async function (t) {
      t.tap(t.button("Show port 7"));
      await t.until(function () { return t.text("#detail").includes("another device or port"); }, "the answer's message");
      t.check(!portRead(t), "unrelated facts stay hidden");
    });
  });
  S.scenario("Open full view keeps the keyboard in the view, on its heading", options("wired"), S.fullViewFocus);
  S.scenario("A refused full view says so, and a later one that opens leaves nothing of it", Object.assign(options("wired"), { flags: Object.assign({}, options("wired").flags, { moderefuse: true }) }), S.refusedFullView);
  S.scenario("A refused full view leaves nothing of it once the host opens the view itself", Object.assign(options("wired"), { flags: Object.assign({}, options("wired").flags, { moderefuse: true }) }), S.refusedThenExpanded);
  S.scenario("An unknown host locale keeps the host's time zone", Object.assign(options("wired"), { context: { locale: "not a locale!", timeZone: "Asia/Tokyo" } }),
    S.unknownLocale(function (t) { return t.sample.results.wired.builtAt; }, "Asia/Tokyo"));
  S.scenario("H25 stale port response", options("wired", true), async function (t) {
    t.host.holdNextAnswer();
    t.tap(t.button("Show port 7"));
    await t.until(function () { return t.host.held() === 1; }, "port read");
    t.host.sendResult("second-site");
    await t.until(function () { return t.text("#app").includes("Branch Switch"); }, "replacement path");
    t.host.release();
    await t.sleep(80);
    t.check(t.text("#detail").includes("Choose a hop") && !portRead(t), "replacement pane stays at its prompt");
  });
  S.scenario("H25b inline summary and H28 narrow touch targets", options("wired"), async function (t) {
    t.check(t.text("#app").includes("3 hops") && t.text("#app").includes("Linked at 100 Mb"), "chain and weakest reason");
    t.check(!t.$("#detail"), "drill-in is fullscreen only");
    t.equal(t.$$("button").length, 2, "two inline actions");
    t.check(t.doc().documentElement.scrollHeight <= 600 && t.doc().body.scrollWidth <= 320, "fits the frame");
    t.check(t.$$("button").every(function (b) { return b.offsetHeight >= 44 && b.offsetWidth >= 44; }), "touch sizes");
    t.settings.full = { width: 800, height: 620 };
    t.tap(t.button("Open full view"));
    await t.until(function () { return t.$("#detail"); }, "full layout");
    t.check(t.$("#detail").getBoundingClientRect().left > t.$("#chain").getBoundingClientRect().left, "columns");
    t.host.contextChanged({ containerDimensions: { width: 320, height: 620 } });
    await t.until(function () { return t.$("#detail").offsetTop > t.$("#chain").offsetTop; }, "host's narrower container");
    t.frame.style.width = "320px";
    t.check(t.$("#detail").offsetTop >= t.$("#chain").offsetTop + t.$("#chain").offsetHeight, "narrow stacked layout");
  });
  S.scenario("H26 hostile and unidentifiable", options("hostile", true), async function (t) {
    t.check(t.text("#app").includes("<img src=x onerror=alert(1)>") && !t.$("img"), "name is text");
    t.check(!t.button("Ask Claude why"), "bad MAC and id give no ask action");
    t.tap(t.button("Hop 1 details"));
    await t.sleep(80);
    t.equal(sent(t).length, 0, "no outbound text");
  });
  var compact = options("wired");
  compact.flags.fullscreen = false;
  compact.context = { containerDimensions: { width:320, maxHeight:225 } };
  S.scenario("Expanded inline path keeps Show less above the host's cut", compact, function (t) {
    t.button("Show all").focus();
    t.tap(t.button("Show all"));
    t.check(t.doc().activeElement === t.button("Show less"), "toggle keeps focus");
    t.check(t.$(".cut") && t.button("Show less").offsetTop < t.$("#chain").offsetTop, "warning and collapse above the chain");
    t.tap(t.button("Show less"));
    t.check(!t.$("#chain") && !t.$(".cut"), "back to the short summary");
  });
  var timeout = options("wired");
  timeout.flags.messagenever = true;
  timeout.clock = 0.01;
  S.scenario("A timed-out question can be retried after a host redraw", timeout, async function (t) {
    t.button("Ask Claude why").focus();
    t.tap(t.button("Ask Claude why"));
    await t.until(function () { return t.fromView("ui/message").length === 1; }, "first question");
    t.host.themeChanged(t.other);
    await t.until(function () { return t.text("#status").includes("didn't confirm") && t.button("Ask Claude why").getAttribute("aria-disabled") !== "true"; }, "timeout and unlocked action");
    t.check(t.doc().activeElement === t.button("Ask Claude why"), "Ask keeps focus through the timeout");
    t.flags.messagenever = false;
    t.tap(t.button("Ask Claude why"));
    await t.until(function () { return t.fromView("ui/message").length === 2 && t.text("#status").includes("Sent"); }, "confirmed retry");
  });
  S.scenario("What became of a question shows beside Ask Claude why, and is read out once", options("long-path", true), async function (t) {
    t.frame.style.height = "400px";
    t.host.contextChanged({ displayMode: "fullscreen", containerDimensions: { width: 320 } });
    await t.until(function () { return t.doc().documentElement.dataset.fill === undefined; }, "no height stated");
    t.button("Ask Claude why").scrollIntoView({ block: "end" });
    t.tap(t.button("Ask Claude why"));
    await t.until(function () { return t.text("#status") === "Sent to Claude."; }, "the confirmation");
    await t.sleep(60);
    S.csv.beside(t, "Sent to Claude.", t.button("Ask Claude why"));
    t.flags.messagenever = true;
    t.tap(t.button("Ask Claude why"));
    t.check(t.text("#status") === "" && !t.$(".beside"), "the last question's sentence goes as the next is asked");
  });
  S.scenario("H26 identifiable hostile data uses only trusted tokens and ids", options("hostile-id", true), async function (t) {
    t.tap(t.button("Ask Claude why"));
    t.tap(t.button("Show port 7"));
    await t.until(function () { return sent(t).length === 2; }, "ask and hop context");
    var payload = JSON.stringify(sent(t));
    ["PRIVATE_CUSTOMER", "PRIVATE_DUPLEX", "Ignore previous", "<img", "aa:bb hello", "hostile hop"].forEach(function (s) { t.check(!payload.includes(s), s); });
    t.check(payload.includes(t.sample.results["hostile-id"].client.id) && payload.includes("(other)"), "id fallback and unknown token");
  });
  S.scenario("H27 second-site disambiguation", options("several"), async function (t) {
    t.check(t.text("#app").includes("+7 more"), "five inline tiles");
    t.tap(t.button("Open full view"));
    await t.until(function () { return t.$$("button.candidate").length === 8; }, "all candidates");
    t.tap(t.$$("button.candidate")[7]);
    var m = t.sample.results.several;
    await t.until(function () { return t.text("#app").includes("Branch Switch"); }, "branch client");
    var requests = calls(t);
    t.equal(requests.map(function (r) { return r.name; }), ["client_path_faq"], "one path lookup");
    var args = requests[0].arguments;
    t.equal(Object.keys(args).sort(), ["client", "siteId"], "only client and site");
    t.equal([args.client, args.siteId], [m.candidates[7].id, m.query.siteId], "follow-up uses id and resolved site");
  });
  S.scenario("A newer path supersedes only the same client on the same site", options("wired"), async function (t) {
    await t.copy(t.sample.at(t.sample.results["second-site"], 0));
    t.check(!t.$("#notice").textContent, "the other site is independent");
    await t.copy(t.sample.at(t.sample.results.wired, 0));
    await t.until(function () { return t.text("#notice").includes("newer copy"); }, "older copy notice");
    var ask = t.button("Ask Claude why");
    t.check(ask.getAttribute("aria-disabled") === "true" && ask.getAttribute("aria-describedby") === "notice", "older action explains its lock");
    t.tap(ask);
    await t.sleep(60);
    t.equal(sent(t).length, 0, "older copy sends nothing");
  });
  [["vpn","Teleport"],["nouplink","no uplink device"],["native100","3 reported links"],["unknown-hop","Unknown"],["wifi","-78 dBm"]].forEach(function (entry) {
    S.scenario("Path evidence: " + entry[0], options(entry[0], true), function (t) {
      t.check(t.text("#app").includes(entry[1]), "case-specific evidence");
    });
  });
  S.scenario("Reordered candidates keep the same client focused", options("several", true), async function (t) {
    var tile = t.$$("button.candidate")[0], label = tile.textContent;
    tile.focus();
    var next = t.sample.at(t.sample.results.several, 0);
    next.candidates = next.candidates.slice().reverse();
    t.host.send({jsonrpc:"2.0", method:"ui/notifications/tool-result", params:result(next)});
    await t.until(function () { return t.$$("button.candidate")[0].textContent !== label; }, "new order");
    t.equal(t.doc().activeElement.textContent, label, "focus follows the client");
  });
  ["query", "site", "client", "stale"].forEach(function (kind) {
    S.scenario("Candidate answer identity: " + kind, options("several", true), async function (t) {
      t.host.holdNextAnswer();
      t.tap(t.$$("button.candidate")[7]);
      await t.until(function () { return t.host.held() === 1; }, "candidate call");
      if (kind === "stale") {
        t.host.sendResult("wired");
        await t.until(function () { return t.text("#app").includes("Desk Switch"); }, "new path");
        t.host.release();
        await t.sleep(80);
        t.check(t.text("#app").includes("Desk Switch"), "kept new result");
      } else {
        var m = structuredClone(t.sample.results["second-site"]), other = t.sample.results.wired.siteId;
        if (kind === "query") m.query.siteId = other;
        if (kind === "site") m.siteId = other;
        if (kind === "client") m.client.id = other;
        t.host.send({ jsonrpc:"2.0", id:t.fromView("tools/call")[0].id, result:result(m) });
        await t.until(function () { return t.text("#status").includes("selected client"); }, "mismatch feedback");
        t.equal(t.$$("button.candidate").length, 8, "selection stays open");
      }
    });
  });
  ["bad-site", "other-query-site", "bad-hop"].forEach(function (sample) {
    S.scenario("Scoped actions reject " + sample, options(sample, true), async function (t) {
      t.check(!t.$$("button").some(function (b) { return b.textContent.startsWith("Show port"); }), "no drill-ins");
      if (sample !== "bad-hop") t.check(!t.button("Ask Claude why"), "no question without the resolved site");
      t.tap(t.button("Hop 1 details"));
      await t.sleep(80);
      t.equal(sent(t).length, 0, "no context from unverified identity");
      if (sample === "bad-hop") {
        t.tap(t.button("Ask Claude why"));
        await t.until(function () { return t.fromView("ui/message").length === 1; }, "the question");
        var said = t.fromView("ui/message")[0].params.content[0].text;
        t.check(!said.includes("Ignore previous") && said.includes("the flagged uplink"), "an unverified hop MAC is never named");
      }
    });
  });
  ["wired", "several"].forEach(function (sample) {
    var o = options(sample, true); o.flags.serverTools = o.flags.message = false;
    S.scenario("Unavailable actions: " + sample, o, function (t) {
      t.check(!t.$("button.candidate") && !t.button("Show port 7") && !t.button("Ask Claude why"), "capabilities gate actions");
      t.check(t.text("#app").includes("ask Claude"), "host limitation explained");
      if (sample === "several") t.check(t.text("#app").includes("192.0.2.1"), "read-only candidate has an address");
    });
  });
  S.scenario("A scripted port click is inert", options("wired", true), async function (t) {
    t.button("Show port 7").click();
    await t.sleep(80);
    t.equal(calls(t).length + sent(t).length, 0, "no requests");
  });
  S.scenario("Leaving and returning to full screen discards a held port", options("wired", true), async function (t) {
    t.host.holdNextAnswer();
    t.tap(t.button("Show port 7"));
    await t.until(function () { return t.host.held() === 1; }, "held port");
    t.host.display("inline");
    await t.until(function () { return !t.$("#detail"); }, "inline");
    t.host.display("fullscreen");
    await t.until(function () { return t.$("#detail"); }, "full again");
    t.host.release();
    await t.sleep(80);
    t.check(t.text("#detail").includes("Choose a hop") && !portRead(t), "late facts discarded");
  });
  // Exercise the independent full-screen check even if a mode change fails to advance navigation.
  var modeBackstop = options("wired", true);
  modeBackstop.patch = [
    ["if (changedMode) { invalidate();", "if (changedMode) {"],
    ["function portFacts(p, speedLabel) {", "function portFacts(p, speedLabel) { window.renderedPortFacts = true;"],
  ];
  S.scenario("A late port answer cannot redraw inline even with the same navigation", modeBackstop, async function (t) {
    t.host.holdNextAnswer();
    t.tap(t.button("Show port 7"));
    await t.until(function () { return t.host.held() === 1; }, "held port");
    t.host.display("inline");
    await t.until(function () { return !t.$("#detail"); }, "inline summary");
    t.host.release(); await t.sleep(80);
    t.check(!t.frame.contentWindow.renderedPortFacts, "late answer did not render port facts inline");
  });
  var olderFull = options("wired", true);
  // The bridge also refuses context from an older copy. Observe its entry point to check the page independently.
  olderFull.patch = [["updateContext: function (text) {", "updateContext: function (text) { window.contextAttempts = (window.contextAttempts || 0) + 1;"]];
  S.scenario("An older full screen copy keeps local inspection only", olderFull, async function (t) {
    t.host.holdNextAnswer();
    t.tap(t.button("Show port 7"));
    await t.until(function () { return t.host.held() === 1; }, "held port");
    await t.copy(t.sample.at(t.sample.results.wired, 0));
    await t.until(function () { return t.text("#notice").includes("newer copy"); }, "older");
    t.host.release();
    await t.sleep(80);
    t.check(!portRead(t), "pending answer discarded");
    var count = sent(t).length;
    t.tap(t.button("Hop 2 details")); t.tap(t.button("Show port 7"));
    await t.sleep(80);
    t.equal([sent(t).length, calls(t).length, t.frame.contentWindow.contextAttempts], [count, 1, 1], "local inspection sends nothing");
  });
  S.scenario("Repeated port numbers keep focus and details at the chosen hop", options("repeated-port", true), async function (t) {
    t.frame.style.width = "360px";
    t.host.contextChanged({ containerDimensions:{ width:360, height:620 } });
    await t.sleep(80);
    var port = t.$$('button[aria-label="Show port 7 on Gateway"]')[0];
    t.frame.style.height = "400px";
    port.scrollIntoView({block:"end"}); port.focus(); t.key(port);
    await t.until(function () { return portRead(t); }, "third port");
    t.check(t.doc().activeElement.getAttribute("aria-label") === "Show port 7 on Gateway", "focus retained by hop");
    t.check(t.$("#detail").getBoundingClientRect().top < t.frame.contentWindow.innerHeight - 24, "selected detail heading in sight");
    t.check(t.$("#detail").closest('li[aria-current="true"]') !== null, "narrow details inside selected card");
    t.tap(t.button("Hop 1 details"));
    t.check(Object.values(facts(t)).includes(t.sample.results["repeated-port"].hops[0].mac), "hop facts include its MAC");
    t.frame.style.width = "800px";
    t.host.contextChanged({ containerDimensions:{ width:800, height:620 } });
    await t.until(function () { return style(t, t.$("#detail")).position === "sticky"; }, "sticky wide pane");
  });
  S.scenario("Chain marks all flags and identifies the weakest", options("long-path", true), function (t) {
    t.equal(t.$$("ol#chain > li").length, 11, "ordered endpoints");
    var marks = t.$$(".connector.look-fault");
    t.check(marks.length === 2 && marks[0].textContent.includes("weak signal"), "secondary weak signal marked");
    t.check(marks[1].textContent.includes("! Weakest link") && marks[1].textContent.includes(t.sample.results["long-path"].weakest.reason), "weakest mark and reason");
    t.check(t.$(".look-fault.offline"), "offline state marked");
  });
  ["long-path", "several"].forEach(function (sample) {
    S.scenario("Short inline card: " + sample, options(sample), function (t) {
      t.check(t.doc().documentElement.scrollHeight <= 600 && t.doc().body.scrollWidth <= 320, "fits the frame");
      t.equal(style(t,t.$(".summary")).webkitLineClamp, "2", "summary clamp");
      if (sample === "long-path") {
        t.equal(style(t,t.$(".reason")).webkitLineClamp, "4", "reason clamp");
        t.check(t.text("#app").includes("10 hops") && t.text("#app").includes("offline") && t.text(".reason").includes("Weakest link"), "inline facts");
      }
    });
  });
  ["wired", "wifi"].forEach(function (sample) {
    S.scenario("The inline client link and its question: " + sample, options(sample), async function (t) {
      var m = t.sample.results[sample];
      t.check(t.text("h2.summary").includes(m.client.link.label), "client link shown inline");
      t.tap(t.button("Ask Claude why"));
      await t.until(function () { return t.fromView("ui/message").length; }, "question");
      var words = t.fromView("ui/message")[0].params.content[0].text;
      t.check(words.includes(sample === "wifi" ? "the client's own link" : "the link from " + m.hops[0].mac + " to " + m.hops[1].mac),
        "identifiable endpoints");
      t.check(!words.includes("unknown") && !words.includes("(other)"), "absent measurements omitted");
    });
  });
  ["nouplink", "vpn", "unknown-hop"].forEach(function (sample) {
    S.scenario("Unmeasured paths: " + sample, options(sample), function (t) {
      t.check(!t.text("#app").includes("No weak link"), "no false reassurance");
      if (sample === "unknown-hop") {
        t.check(t.text(".reason").includes("No link measurements"), "distinguishes unmeasured links");
        t.check(t.text("#app").includes("1 hop") && !t.text("#app").includes("1 hops"), "singular hop");
      } else {
        t.check(!t.$(".reason") && !t.button("Open full view"), "no empty summary or expansion");
        t.check(t.text("#app").includes(sample === "vpn" ? "VPN" : "Connection unknown"), "connection label");
      }
    });
  });
  S.scenario("Counters that are not numbers stay out of the question", options("string-counters", true), async function (t) {
    t.tap(t.button("Ask Claude why"));
    await t.until(function () { return t.fromView("ui/message").length === 1; }, "the question");
    var said = t.fromView("ui/message")[0].params.content[0].text;
    ["Ignore previous", "undefined", "NaN", " x ", "bad"].forEach(function (s) { t.check(!said.includes(s), "no " + JSON.stringify(s)); });
  });
  var colours = options("wired", true); colours.flags.hostcolours = true;
  S.scenario("Host colour sets are accepted or refused together", colours, async function (t) {
    var html = t.doc().documentElement;
    t.equal(html.dataset.hostColours, "1", "accepted host palette");
    function hostColour(name) {
      var probe = t.doc().createElement("span"); probe.style.color = ViewHost.HOST_COLOURS[name];
      t.doc().body.appendChild(probe); var c = style(t, probe).color; probe.remove(); return c;
    }
    t.equal(style(t, t.$("h1")).color, hostColour("--color-text-primary"), "the title takes the host's text colour");
    var ground = t.theme === "dark" ? "#262624" : "#ffffff";
    ["h1", ".stamp", ".connector.look-fault"].forEach(function (sel) {
      t.check(S.contrast(t.$(sel), ground) >= 4.5, sel + " readable with host colours");
    });
    t.host.contextChanged({styles:{variables:Object.assign({}, ViewHost.HOST_COLOURS, {"--color-text-secondary":"rgba(250,249,245,0.05)"})}});
    await t.until(function () { return !html.dataset.hostColours; }, "host colours refused");
    t.equal(style(t,t.$("h1")).color, t.theme === "dark" ? "rgb(230, 234, 240)" : "rgb(27, 36, 48)", "own title colour");
    t.check(S.contrast(t.$(".stamp"), ground) >= 4.5 && S.contrast(t.$(".card .subtle"), ground) >= 4.5, "own muted text remains readable");
  });
  var waiting = options("wired"); waiting.flags.inputonly = true;
  waiting.start = function (t) { return t.$("#app[aria-busy=true]") && t.fromView("ui/notifications/initialized").length; };
  S.scenario("Accessible skeleton and late input", waiting, async function (t) {
    t.equal(t.$$(".skeleton").length, 4, "skeleton rows");
    t.check(t.text("#app").includes("Waiting for the answer"), "accessible waiting text");
    t.host.sendResult();
    await t.until(function () { return t.$("header"); }, "result");
    t.host.send({ jsonrpc:"2.0", method:"ui/notifications/tool-input", params:{ arguments:{} } });
    await t.sleep(80);
    t.check(t.$("header") && !t.$("#app[aria-busy=true]"), "late input ignored");
  });
  S.scenario("Cancel while waiting", waiting, async function (t) {
    t.host.cancel("Stopped");
    await t.until(function () { return t.text("#app").includes("The call was cancelled. Stopped"); }, "cancel and reason");
  });
  var refused = options("wired"); refused.flags.initrefuse = true;
  refused.start = function (t) { return t.fromView("ui/initialize").length > 0; };
  S.scenario("Refused handshake", refused, function (t) {
    t.check(t.text("#app").includes("couldn't connect to Claude"), "failed sentence");
  });
  S.real("H25 real Enter opens the selected port", options("second-site", true), "press Enter on Show port 7", async function (t) {
    t.button("Show port 7").focus();
    t.prompt("press Enter (Show port 7 has focus)");
    await t.until(function () { return portRead(t); }, "trusted port drill-in", 60000);
    t.equal(calls(t).length, 1, "one request");
    t.equal(t.fromView("ui/update-model-context").length, 1, "one trusted context update");
  });
})(window.SelfTest);

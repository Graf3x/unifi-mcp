/* The client path resource, exercised through the same sandbox and host messages as device diagnostics. */
(function (S) {
  "use strict";
  var offers = { serverTools: true, message: true, updateModelContext: true, fullscreen: true, inline: true };
  function options(sample, full) {
    return { sample: sample, flags: Object.assign({}, offers, { startfull: !!full, max600: !full, phone: true }), width: 320 };
  }
  function calls(t) { return t.fromView("tools/call").map(function (m) { return m.params; }); }
  function sent(t) { return t.fromView("ui/message").concat(t.fromView("ui/update-model-context")); }

  ["wired", "second-site"].forEach(function (sample) {
    S.scenario("H25 port facts from the selected site: " + sample, options(sample, true), async function (t) {
      var m = t.sample.results[sample], port = t.button("Show port 7");
      t.equal(sent(t).length, 0, "nothing sent on mount");
      t.tap(port);
      await t.until(function () { return t.text("#detail").includes("37 drops"); }, "the port answer");
      t.equal(calls(t), [{ name: "device_diagnostics_faq", arguments: { siteId: m.query.siteId, device: m.hops[0].mac, port: 7 } }], "one scoped drill-in");
      ["3 receive errors", "5 send errors", "2 link downs", "4 W", "2 connected", "errors"].forEach(function (s) {
        t.check(t.text("#detail").includes(s), s);
      });
      t.check(!JSON.stringify(sent(t)).includes(m.hops[0].name), "hop name stays in the page");
    });
  });
  ["wrong-device", "wrong-port", "wrong-site"].forEach(function (sample) {
    S.scenario("H25 rejects " + sample, options(sample, true), async function (t) {
      t.tap(t.button("Show port 7"));
      await t.until(function () { return t.text("#detail").includes("Different selection"); }, "the answer's message");
      t.check(!t.text("#detail").includes("37 drops"), "unrelated facts stay hidden");
    });
  });
  S.scenario("H25 stale port response", options("wired", true), async function (t) {
    t.host.holdNextAnswer();
    t.tap(t.button("Show port 7"));
    await t.until(function () { return t.host.held() === 1; }, "port read");
    t.host.sendResult("vpn");
    await t.until(function () { return t.text("#app").includes("Teleport"); }, "replacement path");
    t.host.release();
    await t.sleep(80);
    t.check(!t.text("#app").includes("37 drops"), "late result discarded");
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
  S.scenario("H26 hostile and unidentifiable", options("hostile"), function (t) {
    t.check(t.text("#app").includes("<img src=x onerror=alert(1)>") && !t.$("img"), "name is text");
    t.check(!t.button("Ask Claude why"), "bad MAC and id give no ask action");
    t.equal(sent(t).length, 0, "no outbound text");
  });
  var compact = options("wired");
  compact.flags.fullscreen = false;
  compact.context = { containerDimensions: { width:320, maxHeight:225 } };
  S.scenario("Expanded inline path keeps Show less above the host's cut", compact, function (t) {
    t.tap(t.button("Show all"));
    t.check(t.$(".cut") && t.button("Show less").offsetTop < t.$("#chain").offsetTop, "warning and collapse above the chain");
    t.tap(t.button("Show less"));
    t.check(!t.$("#chain") && !t.$(".cut"), "back to the short summary");
  });
  var timeout = options("wired");
  timeout.flags.messagenever = true;
  timeout.clock = 0.01;
  S.scenario("A timed-out question can be retried after a host redraw", timeout, async function (t) {
    t.tap(t.button("Ask Claude why"));
    await t.until(function () { return t.fromView("ui/message").length === 1; }, "first question");
    t.host.themeChanged(t.other);
    await t.until(function () { return t.text("#status").includes("didn't confirm") && !t.button("Ask Claude why").disabled; }, "timeout and unlocked action");
    t.flags.messagenever = false;
    t.tap(t.button("Ask Claude why"));
    await t.until(function () { return t.fromView("ui/message").length === 2 && t.text("#status").includes("Sent"); }, "confirmed retry");
  });
  S.scenario("H26 identifiable hostile data uses only trusted tokens and ids", options("hostile-id", true), async function (t) {
    t.tap(t.button("Ask Claude why"));
    t.tap(t.button("Show port 7"));
    await t.until(function () { return sent(t).length === 2; }, "ask and hop context");
    var payload = JSON.stringify(sent(t));
    ["PRIVATE_CUSTOMER", "Ignore previous", "<img", "aa:bb hello", "hostile hop"].forEach(function (s) { t.check(!payload.includes(s), s); });
    t.check(payload.includes(t.sample.results["hostile-id"].client.id) && payload.includes("(other)"), "id fallback and unknown token");
  });
  S.scenario("H27 second-site disambiguation", options("several"), async function (t) {
    t.check(t.text("#app").includes("+3 more"), "five inline tiles");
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
    if (ask) t.tap(ask);
    await t.sleep(60);
    t.equal(sent(t).length, 0, "older copy sends nothing");
  });
  [["vpn","Teleport"],["nouplink","no uplink device"],["native100","No weak link found"],["unknown-hop","Unknown"],["wifi","-78 dBm"]].forEach(function (entry) {
    S.scenario("Path evidence: " + entry[0], options(entry[0], true), function (t) {
      t.check(t.text("#app").includes(entry[1]), "case-specific evidence");
    });
  });
  S.real("H25 real Enter opens the selected port", options("second-site", true), "press Enter on Show port 7", async function (t) {
    t.button("Show port 7").focus();
    t.prompt("press Enter (Show port 7 has focus)");
    await t.until(function () { return t.text("#detail").includes("37 drops"); }, "trusted port drill-in", 60000);
    t.equal(calls(t).length, 1, "one request");
    t.equal(t.fromView("ui/update-model-context").length, 1, "one trusted context update");
  });
})(window.SelfTest);

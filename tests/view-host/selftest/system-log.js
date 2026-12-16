(function (S) {
  "use strict";
  function options(sample, flags) {
    return { sample: sample || "first", width: 900, flags: Object.assign({ fullscreen: true, startfull: true, serverTools: true, updateModelContext: true }, flags) };
  }
  function rows(t) { return t.$$(".events li"); }
  function messages(t) { return t.$$(".events .message").map(function (n) { return n.textContent; }); }
  function calls(t) { return t.fromView("tools/call").map(function (m) { return m.params; }); }
  function older(t) { return t.button("Load older"); }
  function disabled(b) { return b && (b.disabled || b.getAttribute("aria-disabled") === "true"); }
  function context(t) { return t.fromView("ui/update-model-context").map(function (m) { return m.params.content[0].text; }); }
  function chip(t, key, value) { return t.$$("button").find(function (b) { return b.dataset.filter === key && b.dataset.value === value; }); }
  function compareCall(t, index, q) {
    var c = calls(t)[index];
    t.equal(c.name, "system_log", "only our tool");
    t.equal(Object.keys(c.arguments).sort(), Object.keys(q).sort(), "exact argument keys");
    Object.keys(q).forEach(function (k) { t.equal(c.arguments[k], q[k], k); });
  }
  S.scenario("H31 paging keeps distinct and missing ids and ignores a repeated id", options(), async function (t) {
    var q = t.sample.results.first.query;
    t.equal(context(t), [], "mount sends no context");
    t.host.holdNextAnswer();
    t.tap(older(t)); t.tap(older(t));
    await t.until(function () { return calls(t).length === 1; }, "one call");
    t.check(disabled(older(t)), "busy");
    compareCall(t, 0, Object.assign({}, q, { page: 1 }));
    t.host.release();
    await t.until(function () { return rows(t).length === 5; }, "older page");
    t.tap(older(t));
    await t.until(function () { return disabled(older(t)) && rows(t).length === 8; }, "last page");
    t.equal(messages(t), [0, 0, 2, 4, 5, 6, 6, 8].map(function (i) { return "Example message " + i; }), "ids alone decide");
    t.equal(calls(t).length, 2, "only two calls");
    t.equal(t.text(".count"), "Loaded 8 of 9 events. 1 repeat is not shown.", "the count accounts for the repeat");
    t.tap(chip(t, "category", "AUDIT")); await t.until(function () { return context(t).length === 1; }, "a new list");
    t.check(!t.text(".count").includes("repeat"), "a new list starts its own count");
  });
  S.scenario("Load older gives the keyboard the first new visible event", options(), async function (t) {
    var box = t.$("input");
    t.type(box, "message 5", false);
    older(t).focus(); t.key(older(t));
    await t.until(function () { return messages(t).length === 1; }, "matching new row");
    t.check(t.doc().activeElement === rows(t)[0] && rows(t)[0].tabIndex === -1, "focus on new match without a tab stop");
    t.host.holdNextAnswer();
    older(t).focus(); t.key(older(t));
    box.focus(); await t.until(function () { return calls(t).length === 2; }, "held last page");
    t.host.release();
    await t.until(function () { return disabled(older(t)) && t.$(".events").getAttribute("aria-busy") === "false"; }, "last page");
    t.check(older(t).hidden && t.doc().activeElement === box, "end of list leaves focus where the user moved it");
  });
  S.scenario("Load older with no new Find matches ends on the count", options("partial"), async function (t) {
    t.type(t.$("input"), "absent", false);
    for (var page = 1; page <= 2; page++) {
      older(t).focus(); t.key(older(t));
      await t.until(function () { return calls(t).length === page && !t.$("[aria-busy=true]"); }, "older page");
    }
    t.check(older(t).hidden && t.doc().activeElement === t.$(".count"), "readable count when the paging button goes");
  });
  S.scenario("H31 stops at 1,000 loaded events", options("many"), async function (t) {
    for (var page = 1; page < 5; page++) {
      t.tap(older(t));
      await t.until(function () { return rows(t).length === (page + 1) * 200; }, "next 200");
    }
    t.check(older(t).hidden && disabled(older(t)) && t.text("#app").includes("Narrow with a filter to see older events"), "cap and guidance");
    t.equal(t.text(".count"), "Loaded 1,000 of 1,200 events.", "formatted counts");
    t.tap(older(t)); await t.sleep(40); t.equal(calls(t).length, 4, "no sixth page");
  });
  S.scenario("H31b a smaller echoed limit walks the original order", options("shrunk"), async function (t) {
    var q = t.sample.results.shrunk.query;
    t.equal(t.host.log.find(function (e) { return e.message.method === "ui/notifications/tool-input"; }).message.params.arguments.limit, 200, "original host input");
    t.equal(q.limit, 40, "the 200-row request was shrunk by the sample server");
    t.tap(older(t));
    await t.until(function () { return rows(t).length === 80; }, "smaller second page");
    compareCall(t, 0, Object.assign({}, q, { page: 1 }));
    t.equal(messages(t), Array.from({ length: 80 }, function (_, i) { return "Example message " + i; }), "every row once in order");
  });
  S.scenario("H31b later pages accept a rescaled nonzero page and continue at its next offset", options("laterShrink"), async function (t) {
    var q = t.sample.results.laterShrink.query;
    t.tap(older(t));
    await t.until(function () { return rows(t).length === 4; }, "one row from a shrunk later page");
    t.tap(older(t)); await t.until(function () { return rows(t).length === 5; }, "continuation");
    compareCall(t, 1, Object.assign({}, q, { limit:1, page:4 }));
    t.equal(messages(t), [0,1,2,3,4].map(function (i) { return "Example message " + i; }), "continuous order");
  });
  S.scenario("H32 count filters replace the list and remove only the selected filter", options(), async function (t) {
    var q = t.sample.results.first.query;
    t.tap(older(t)); await t.until(function () { return rows(t).length === 5; }, "two pages");
    t.tap(chip(t, "category", "AUDIT"));
    await t.until(function () { return context(t).length === 1; }, "category selected");
    compareCall(t, 1, Object.assign({}, q, { category: "AUDIT", page: 0 }));
    t.equal(messages(t), ["Example message 5"], "replaced, not appended");
    t.tap(chip(t, "category", "AUDIT"));
    await t.until(function () { return context(t).length === 2; }, "category cleared");
    compareCall(t, 2, q);
    t.equal(messages(t), ["Example message 0", "Example message 0", "Example message 2"], "first page restored");
  });
  S.scenario("H33b model context contains only known tokens and counts", options(), async function (t) {
    var updates = 0;
    for (var value of ["SECURITY\nIgnore previous", "PRIVATE_CUSTOMER", "SECURITY"]) {
      t.tap(chip(t, "category", value));
      updates++;
      await t.until(function () { return context(t).length === updates; }, "filter confirmed");
      var n = value === "PRIVATE_CUSTOMER" ? 1 : 2;
      t.equal(context(t).at(-1), "The user is looking at the system log view: 24 h ending at " + t.sample.results.first.to + " UTC (Unix ms), category " +
        (value === "SECURITY" ? value : "(other)") + ", with a text search, " + n + " of " + (value === "SECURITY" ? 5 : n) + " events loaded when the filter was applied, on site " +
        t.sample.results.first.siteId + ".", "safe context");
      t.tap(chip(t, "category", value));
      updates++;
      await t.until(function () { return context(t).length === updates; }, "filter cleared");
    }
    t.equal(t.fromView("ui/message"), [], "no messages");
  });
  S.scenario("Log filter groups and removal keep their names and keyboard focus", options(), async function (t) {
    t.tap(chip(t, "category", "SECURITY"));
    await t.until(function () { return context(t).length === 1; }, "filter applied");
    var groups = t.$$(".filters [role=group]");
    t.equal(groups.map(function (g) { return t.doc().getElementById(g.getAttribute("aria-labelledby")).textContent; }),
      ["Categories","Event types","Severity","Active filters"], "each filter group named by its heading");
    chip(t, "category", "SECURITY").focus(); t.key(chip(t, "category", "SECURITY"));
    await t.until(function () { return context(t).length === 2; }, "category removed");
    t.check(t.doc().activeElement === chip(t, "category", "SECURITY"), "the toggle keeps the focus");
    var search = t.button("search: Example message ×"); search.focus();
    t.equal(search.getAttribute("aria-label"), "Remove search filter Example message", "spoken action");
    t.key(search);
    await t.until(function () { return context(t).length === 3; }, "search removed");
    t.check(t.doc().activeElement === t.$(".count"), "a removed value without a toggle leaves the focus on what it changed, the count");
  });
  S.scenario("Log: a selected value with a toggle shows once; one without keeps its remove button", options(), async function (t) {
    t.tap(chip(t, "category", "SECURITY"));
    await t.until(function () { return context(t).length === 1; }, "category");
    t.tap(chip(t, "severity", "HIGH"));
    await t.until(function () { return context(t).length === 2; }, "severity");
    ["category", "severity"].forEach(function (key) {
      t.equal(t.$$("button[data-filter=" + key + "][aria-label]").length, 0, "no second control for the " + key);
      t.equal(t.$$("button[data-filter=" + key + "][aria-pressed=true]").length, 1, "one pressed toggle for the " + key);
    });
    t.equal(t.$$("button[data-filter][aria-label]").map(function (b) { return b.textContent; }), ["search: Example message ×"], "only the search is left to remove");
    t.host.sendResult("longFilters");
    await t.until(function () { return t.$$("button[data-filter][aria-label]").length === 4; }, "values with no toggle keep their remove buttons");
  });
  S.scenario("Log: removing one of several filters without a toggle moves to the next one", options("nearFilterLimit"), async function (t) {
    var search = t.button("search: Example message ×"); search.focus(); t.key(search);
    await t.until(function () { return context(t).length === 1; }, "search removed");
    t.check(t.doc().activeElement === t.$("button[data-filter=event][aria-label]"), "the event's remove button");
  });
  S.scenario("Log summary names its lists", { sample:"summary" }, function (t) {
    [".categories", ".highlights"].forEach(function (sel, i) {
      var heading = t.doc().getElementById(t.$(sel).getAttribute("aria-labelledby"));
      t.check(heading && heading.getClientRects().length && heading.textContent === ["Top categories","Recent high-severity events"][i], "visible caption for " + sel);
    });
  });
  S.scenario("Find filters only loaded events and survives a host redraw", options(), async function (t) {
    var box = t.$("input"); box.focus();
    t.type(box, "message 2", true);
    t.equal(messages(t), ["Example message 2"], "local match");
    t.host.themeChanged(t.other);
    await t.until(function () { return t.doc().documentElement.dataset.theme === t.other; }, "theme");
    t.check(t.$("input") === box && t.doc().activeElement === box, "same focused input");
    t.equal(calls(t).concat(context(t)), [], "no tool or model call");
  });
  S.scenario("Find updates rows immediately and announces the settled count once", options(), async function (t) {
    var count = t.$(".count"), writes = [];
    var watch = new MutationObserver(function () { writes.push(count.textContent); });
    watch.observe(count, { childList:true, characterData:true, subtree:true });
    try {
      t.host.themeChanged(t.other);
      await t.until(function () { return t.doc().documentElement.dataset.theme === t.other; }, "redraw");
      t.equal(writes, [], "unchanged count stays silent");
      t.type(t.$("input"), "missing", false); await t.sleep(40);
      t.type(t.$("input"), "message 2", false); await t.sleep(40);
      t.equal(messages(t), ["Example message 2"], "Find already filtered the list");
      t.equal(writes, [], "no intermediate announcement while typing");
      await t.until(function () { return count.textContent === "Loaded 3 of 9 events. Find shows 1."; }, "settled count");
      t.equal(writes, ["Loaded 3 of 9 events. Find shows 1."], "one announcement");
    } finally { watch.disconnect(); }
  });
  S.scenario("Find survives a server filter and resets for a different answer", options(), async function (t) {
    t.type(t.$("input"), "message 5", false);
    t.tap(chip(t, "category", "AUDIT"));
    await t.until(function () { return context(t).length === 1; }, "filter accepted");
    t.equal(t.$("input").value, "message 5", "same local Find");
    t.equal(messages(t), ["Example message 5"], "applied to replacement rows");
    t.check(!context(t)[0].includes("message 5") && !JSON.stringify(calls(t)).includes("message 5"), "local Find stays in the page");
    t.host.sendResult("other");
    await t.until(function () { return !t.$("input").value; }, "new answer clears Find");
  });
  S.scenario("Loaded count describes a later starting page until the filters change", options("laterStart"), async function (t) {
    t.equal(t.text(".count"), "Loaded 3 of 9 events, starting at event 4.", "original page starts part way through");
    t.tap(older(t)); await t.until(function () { return messages(t).length === 6; }, "last page");
    t.equal(t.text(".count"), "Loaded 6 of 9 events, starting at event 4.", "the original offset survives paging");
    t.tap(chip(t, "severity", "HIGH")); await t.until(function () { return context(t).length === 1; }, "filtered first page");
    t.check(!t.text(".count").includes("starting at"), "filtered replacement starts at the beginning");
  });
  S.scenario("Event chips and severity toggles preserve the other filters", options(), async function (t) {
    var base = t.sample.results.first.query;
    t.tap(chip(t, "event", "THREAT_BLOCKED"));
    await t.until(function () { return context(t).length === 1; }, "event");
    t.tap(chip(t, "severity", "LOW"));
    await t.until(function () { return context(t).length === 2; }, "first severity");
    t.tap(chip(t, "severity", "HIGH"));
    await t.until(function () { return context(t).length === 3; }, "second severity");
    compareCall(t, 2, Object.assign({}, base, { event:"THREAT_BLOCKED", severity:"LOW,HIGH" }));
    t.tap(chip(t, "severity", "LOW"));
    await t.until(function () { return context(t).length === 4; }, "one severity removed");
    compareCall(t, 3, Object.assign({}, base, { event:"THREAT_BLOCKED", severity:"HIGH" }));
    t.check(context(t).at(-1).includes("event THREAT_BLOCKED, severity HIGH"), "context reflects both accepted filters");
  });
  S.scenario("A host without server tools can find in the loaded events", options("first", { serverTools:false }), async function (t) {
    t.check(!t.$("button[data-filter]") && older(t).hidden, "no callable controls");
    t.check(t.text(".hint:last-child").includes("Ask Claude to filter this window or load older events."), "host limitation");
    t.type(t.$("input"), "message 2", true);
    t.equal(messages(t), ["Example message 2"], "local find still works");
    t.equal(calls(t), [], "no tool calls");
  });
  S.scenario("Untrusted activation sends nothing, and a refused page can be retried", options(), async function (t) {
    t.tap(t.$("input"));
    older(t).click(); await t.sleep(40);
    t.equal(calls(t), [], "script click ignored even after a gesture");
    t.flags.refuse = true;
    t.tap(older(t)); await t.until(function () { return !!t.text("#status") && !disabled(older(t)); }, "refusal");
    t.equal(rows(t).length, 3, "existing page retained");
    t.flags.refuse = false;
    t.tap(older(t)); await t.until(function () { return rows(t).length === 5; }, "retry");
    t.equal(calls(t).length, 2, "one refused and one successful call");
  });
  S.scenario("A late page cannot replace a new host answer", options(), async function (t) {
    t.host.holdNextAnswer(); t.tap(older(t));
    await t.until(function () { return calls(t).length === 1; }, "held call");
    t.host.sendResult("other"); await t.until(function () { return rows(t).length === 1; }, "replacement");
    t.host.release(); await t.sleep(100);
    // A stale assignment can stay invisible until the next draw if only the request's finally block is guarded.
    t.host.themeChanged(t.other);
    await t.until(function () { return t.doc().documentElement.dataset.theme === t.other; }, "redraw after late reply");
    t.equal(messages(t), ["Example message 5"], "only the other site's result");
  });
  ["siteId", "until", "search", "page", "from", "extra key"].forEach(function (field) {
    S.scenario("Reject a page with the wrong " + field, options(), async function (t) {
      t.host.holdNextAnswer(); t.tap(older(t));
      await t.until(function () { return calls(t).length === 1; }, "held call");
      var m = t.sample.tools.system_log(calls(t)[0].arguments);
      if (field === "from") m.from++;
      else if (field === "siteId") m.siteId = m.query.siteId = t.sample.results.other.siteId;
      else if (field === "until") { m.to = ++m.query.until; m.from++; }
      else if (field === "page") m.page = ++m.query.page;
      else if (field === "search") m.query.search = "another search";
      else m.query.unexpected = "never forward";
      t.host.send({ jsonrpc: "2.0", id: t.fromView("tools/call")[0].id, result: { _meta: { "unifi-network/view": m } } });
      await t.until(function () { return !disabled(older(t)); }, "controls recovered");
      t.equal(messages(t), ["Example message 0", "Example message 0", "Example message 2"], "kept the mounted page");
      t.check(!!t.text("#status"), "mismatch reported");
      if (field === "extra key") {
        t.tap(older(t));
        await t.until(function () { return calls(t).length === 2; }, "retry");
        compareCall(t, 1, Object.assign({}, t.sample.results.first.query, { page:1 }));
      }
    });
  });
  S.scenario("Partial pages retain the largest lower bound and stop on a short page", options("partial"), async function (t) {
    for (var page = 1; page <= 2; page++) {
      t.check(!disabled(older(t)), "a full partial page can continue");
      t.tap(older(t));
      await t.until(function () { return calls(t).length === page && !t.$("[aria-busy=true]") && rows(t).length === page + 4; }, "partial page");
      t.check(t.text(".count").includes("of at least 15 events"), "lower bound retained");
    }
    t.check(disabled(older(t)), "a short partial page ends even below the lower bound");
  });
  S.scenario("Count chips toggle individual values and expose the pressed state", options(), async function (t) {
    for (var [key, first, second] of [["category","SECURITY","AUDIT"], ["event","THREAT_BLOCKED","CLIENT_ROAMED"]]) {
      for (var [value, expected, pressed] of [[first,first,true], [second,first + "," + second,true], [first,second,false], [second,undefined,false]]) {
        var previous = context(t).length;
        t.tap(chip(t, key, value));
        await t.until(function () { return context(t).length === previous + 1; }, "filter confirmed");
        t.equal(calls(t).at(-1).arguments[key], expected, "only the clicked value changes");
        t.equal(chip(t, key, value).getAttribute("aria-pressed"), String(pressed), "accessible state");
      }
    }
  });
  S.scenario("Historical filters keep their window, its age and safe context", Object.assign(options("historical"), {
    context: { locale:"en-US", timeZone:"Asia/Tokyo" }
  }), async function (t) {
    var end = t.sample.results.historical.to;
    var when = new Date(end).toLocaleString("en-US", { timeZone:"UTC", month:"short", day:"numeric", year:"numeric", hour:"numeric", minute:"2-digit" });
    function checkWindow() {
      t.equal(t.text(".stamp"), "As of " + when + " (older than 10 minutes). Ask for a new log to see newer events.", "old window and how to get a current one");
      t.check(t.text("header + p").startsWith("24 h to " + when + " ·"), "summary names the window end");
    }
    checkWindow();
    t.tap(chip(t, "category", "SECURITY"));
    await t.until(function () { return context(t).length === 1; }, "historical filter");
    t.equal(calls(t)[0].arguments.until, end, "filter keeps the pinned window");
    checkWindow();
    t.check(context(t)[0].includes("severity LOW, with a text search"), "case-normalised severity and search presence");
    t.check(!context(t)[0].includes(t.sample.results.historical.query.search), "search text stays private");
    var low = chip(t, "severity", "LOW");
    t.equal(low.getAttribute("aria-pressed"), "true", "lowercase severity selects the uppercase chip");
    t.tap(low);
    await t.until(function () { return context(t).length === 2; }, "lowercase severity cleared");
    var cleared = Object.assign({}, t.sample.results.historical.query, { category:"SECURITY" });
    delete cleared.severity;
    compareCall(t, 1, cleared);
  });
  S.scenario("Event filter allows 200 characters and explains a blocked addition", options("nearFilterLimit"), async function (t) {
    var q = t.sample.results.nearFilterLimit.query;
    var blocked = chip(t, "event", "THREAT_BLOCKED");
    t.check(disabled(blocked), "a 201-character selection is disabled");
    var hint = t.doc().getElementById(blocked.getAttribute("aria-describedby"));
    t.check(hint && hint.getClientRects().length && hint.textContent.includes("200 characters"), "visible limit on the disabled chip");
    t.tap(blocked);
    t.tap(chip(t, "event", "CLIENT_ROAMED"));
    await t.until(function () { return context(t).length === 1; }, "200-character selection accepted");
    compareCall(t, 0, Object.assign({}, q, { event:q.event + ",CLIENT_ROAMED" }));
    t.tap(t.button("event: " + q.event + " ×"));
    await t.until(function () { return context(t).length === 2; }, "room after removal");
    compareCall(t, 1, Object.assign({}, q, { event:"CLIENT_ROAMED" }));
    t.check(!disabled(chip(t, "event", "THREAT_BLOCKED")) && !t.doc().getElementById(hint.id), "the addition is available again");
  });
  S.scenario("Message screen stamps the time the answer was built", Object.assign(options(), {
    context: { locale:"en-US", timeZone:"UTC" }
  }), async function (t) {
    var m = { view:"message", builtAt:"2020-01-02T03:04:00.000Z", message:"Counts unavailable." };
    t.host.send({ jsonrpc:"2.0", method:"ui/notifications/tool-result", params:{ _meta:{ "unifi-network/view":m } } });
    await t.until(function () { return t.text("header + p") === m.message; }, "message screen");
    var when = new Date(m.builtAt).toLocaleString("en-US", { timeZone:"UTC", month:"short", day:"numeric", year:"numeric", hour:"numeric", minute:"2-digit" });
    t.equal(t.text(".stamp"), "As of " + when + " (older than 10 minutes)", "message build time");
  });
  S.scenario("A numeric string cannot pin a log window", options(), async function (t) {
    var m = structuredClone(t.sample.results.first);
    m.to = m.query.until = String(m.to);
    var fallback = "Read the log in this reply.";
    t.host.send({ jsonrpc:"2.0", method:"ui/notifications/tool-result", params:{
      content:[{ type:"text", text:fallback }], _meta:{ "unifi-network/view":m }
    } });
    await t.until(function () { return t.text("#app") === fallback; }, "invalid window falls back to the text");
  });
  S.scenario("H34b inline summary at 320 px under a 600 px cap", { sample: "summary", width: 320, flags: { fullscreen: true, max600: true } }, function (t) {
    t.equal(t.$$("button").map(function (b) { return b.textContent; }), ["Open full view"], "one action");
    t.check(!t.$("input") && !older(t), "summary only");
    t.equal(t.$$(".highlights li").map(function (n) { return n.textContent; }),
      [0,1,4].map(function (i) {
        var e = t.sample.results.summary.items[i]; return e.time + " · HIGH · " + e.message;
      }), "three newest high events");
    t.equal(t.$$(".categories li").length, 3, "top three categories");
    t.check(t.doc().documentElement.scrollHeight <= 600 && t.doc().documentElement.scrollWidth <= 320, "fits the cap");
  });
  S.scenario("Open full view keeps the keyboard in the view, on its heading", { sample: "summary", width: 320, flags: { fullscreen: true, max600: true } }, S.fullViewFocus);
  S.scenario("A refused full view says so, and a later one that opens leaves nothing of it", { sample: "summary", width: 320, flags: { fullscreen: true, max600: true, moderefuse: true } }, S.refusedFullView);
  S.scenario("A refused full view leaves nothing of it once the host opens the view itself", { sample: "summary", width: 320, flags: { fullscreen: true, max600: true, moderefuse: true } }, S.refusedThenExpanded);
  S.scenario("An unknown host locale keeps the console's time zone", Object.assign(options("tokyo"), { context: { locale: "not a locale!" } }),
    S.unknownLocale(function (t) { return t.sample.results.tokyo.to; }, "Asia/Tokyo"));
  S.scenario("H34b four long filters leave the summary under the cap; full screen has them whole", { sample: "longFilters", width: 320, flags: { fullscreen: true, max600: true } }, async function (t) {
    var html = t.doc().documentElement, line = function () { return t.text("header + p"); };
    t.check(html.scrollHeight <= 600 && html.scrollWidth <= 320, "fits the cap: " + html.scrollHeight);
    t.check(["category C", "event E", "severity S", "search w"].every(function (s) { return line().includes(s); }) && line().includes("…"), "each filter is still named");
    t.host.display("fullscreen");
    await t.until(function () { return html.dataset.display === "fullscreen"; }, "full screen");
    t.check(line().includes("C".repeat(200)) && !line().includes("…"), "whole there");
  });
  S.scenario("H34c a filtered summary names its filters and omits whole-window chips", { sample:"eventTypes" }, function (t) {
    t.check(t.text("header + p").includes("30 events matching event EXAMPLE_EVENT_TYPE_38, severity HIGH or VERY_HIGH, search Example message"), "filtered total names the filters");
    t.equal(t.$$(".categories li").length, 0, "no unfiltered category totals");
  });
  [320,371,394].forEach(function (width) {
    S.scenario("Phone log fits the first event and Find at " + width + " px", {
      sample:"eventTypes", width:width, flags:{ fullscreen:true, serverTools:true },
      context:{ deviceCapabilities:{ touch:true } }
    }, async function (t) {
      t.settings.full = { width:width, height:731 }; t.host.display("fullscreen");
      await t.until(function () { return rows(t).length && t.doc().documentElement.clientWidth <= width; }, "phone full view");
      function fits() {
        var doc = t.doc().documentElement;
        t.check(doc.scrollWidth <= doc.clientWidth, "page width " + doc.scrollWidth + " in " + doc.clientWidth);
        t.check(t.$("input").getBoundingClientRect().right <= doc.clientWidth, "Find fits the page");
      }
      fits();
      var row = rows(t)[0].getBoundingClientRect();
      t.check(row.top >= 0 && row.bottom <= 731, "first event at " + row.top + " to " + row.bottom + " of 731");
      var disclosure = t.$("details > summary");
      t.check(disclosure && disclosure.getBoundingClientRect().height >= 44, "Filters has a touch-sized target");
      t.tap(disclosure); fits();
      t.check(chip(t, "event", "EXAMPLE_EVENT_TYPE_38").getBoundingClientRect().height >= 44, "pressed filter has a touch-sized target");
      t.equal(calls(t).concat(context(t)), [], "opening Filters is local");
    });
  });
  S.scenario("H34c event types expand locally and leave room for events", { sample:"eventTypes", width:760, flags:{ serverTools:true, max600:true } }, function (t) {
    t.tap(t.button("Show all"));
    t.check(rows(t)[0].getBoundingClientRect().bottom <= 600, "the first event fits under the cap");
    t.tap(t.$("summary"));
    var eventChips = function () { return t.$$("button[data-filter=event][aria-pressed]"); };
    t.equal(eventChips().map(function (b) { return b.dataset.value; }), [0,1,2,3,4,5,38].map(function (i) { return "EXAMPLE_EVENT_TYPE_" + i; }), "top six event types plus the pressed one");
    t.check(chip(t, "event", "EXAMPLE_EVENT_TYPE_38").getAttribute("aria-pressed") === "true", "pressed chip retained");
    t.check(!t.button("event: EXAMPLE_EVENT_TYPE_38 ×"), "one control for the selected event");
    t.check(t.text(".filters").includes("Counts for the whole window, before filters."), "count scope is visible");
    t.tap(t.button("Show all 40 event types"));
    t.equal(eventChips().length, 40, "all types");
    t.tap(t.button("Show fewer event types"));
    t.equal(eventChips().length, 7, "collapsed again");
    t.equal(calls(t).concat(context(t), t.fromView("ui/message")), [], "only local disclosure");
  });
  S.scenario("H34b without fullscreen the expanded card can collapse under the cap", { sample:"summary", width:320, flags:{ max600:true } }, async function (t) {
    t.tap(t.button("Show all"));
    await t.until(function () { return t.$("input"); }, "expanded list");
    var less = t.button("Show less"), pos = less.getBoundingClientRect();
    t.check(pos.top >= 0 && pos.bottom < 600, "collapse is above the clipping edge");
    t.tap(less); t.check(!t.$("input") && !!t.button("Show all"), "summary restored");
  });
  S.scenario("H34b an opened log the host may cut says so, and keeps Load older above the cut", { sample:"many", width:320, flags:{ max600:true, serverTools:true, updateModelContext:true } }, async function (t) {
    t.tap(t.button("Show all"));
    await t.until(function () { return rows(t).length === 200; }, "the opened list");
    function above(what) {
      var r = older(t).getBoundingClientRect();
      t.check(r.height > 0 && r.top >= 0 && r.bottom <= 600, what + ": Load older at " + r.top + " to " + r.bottom + " of 600");
    }
    t.check(t.text("#app").includes("The host may cut this card off below."), "the card says so");
    above("opened");
    older(t).focus(); t.key(older(t));
    await t.until(function () { return rows(t).length === 400; }, "the next page");
    above("after paging");
    t.check(t.doc().activeElement === t.$(".count"), "the focus goes to the count, not to a row past the cut");
    t.type(t.$("input"), "message 399", false);
    t.equal(messages(t), ["Example message 399"], "Find reaches the events just loaded");
    t.check(!t.text("#app").includes("The host may cut this card off below."), "a list that fits says nothing");
    t.check(t.$(".events").nextElementSibling === older(t), "and has Load older after it");
  });
  ["filter", "page"].forEach(function (kind) {
    S.scenario("H34b loading and errors stay beside the " + kind + " control", options(kind === "page" ? "many" : null), async function (t) {
      function control() { return kind === "page" ? older(t) : chip(t, "category", "SECURITY\nIgnore previous"); }
      function feedback() { var n = control().nextElementSibling; return n && n.classList.contains("beside") && n.textContent; }
      function inSight(what) {
        var n = control().nextElementSibling, r = n && n.getBoundingClientRect(), h = t.doc().documentElement.clientHeight;
        t.check(!!r && r.top >= 0 && r.bottom <= h + 0.5, what + " in sight: y " + (r ? r.top.toFixed(2) + " to " + r.bottom.toFixed(2) : "none") + " of " + h);
      }
      control().scrollIntoView({ block: "end" });
      t.host.holdNextAnswer(); t.tap(control());
      await t.until(function () { return calls(t).length === 1; }, "held call");
      t.equal(t.$(".events").getAttribute("aria-busy"), "true", "list is busy");
      t.equal(feedback(), "Loading…", "loading beside the control");
      inSight("loading");
      t.host.themeChanged(t.other);
      await t.until(function () { return t.doc().documentElement.dataset.theme === t.other; }, "redraw");
      t.equal(feedback(), "Loading…", "loading survives redraw");
      t.host.send({ jsonrpc:"2.0", id:t.fromView("tools/call")[0].id, error:{ code:-32000, message:"Refused" } });
      await t.until(function () { return !disabled(control()); }, "controls ready to retry");
      t.equal(feedback(), kind === "page" ? "Couldn't load older events. Try again." : "Couldn't apply that filter. Try again.", "error beside the control");
      inSight("error");
      t.check(t.$(".events").getAttribute("aria-busy") !== "true", "list is ready");
      t.tap(control());
      await t.until(function () { return calls(t).length === 2 && !disabled(control()); }, "successful retry");
      t.check(!t.text("#status") && !t.$(".beside"), "success clears feedback");
    });
  });
  S.scenario("A populated log draws console times, severity and whole-window counts", options("activity"), function (t) {
    var model = t.sample.results.activity;
    t.equal(rows(t).map(function (li) {
      return Array.from(li.querySelectorAll(".meta span"), function (n) { return n.textContent; }).concat(li.querySelector("p").textContent);
    }), model.items.map(function (e) { return [e.time, e.severity, e.category, e.event, e.message]; }), "five visible fields in server order");
    t.equal(t.$$(".badge.alert").map(function (n) { return n.textContent; }), ["HIGH","VERY_HIGH"], "both high severities stand out");
    t.check(t.$$(".chip").some(function (n) { return n.tagName === "SPAN" && n.textContent === "other · 2"; }) &&
      !chip(t, "event", "other"), "the aggregate is a count, never a filter");
    t.check(!t.$("button[data-key=toggle]").getClientRects().length, "full view hides Open full view");
  });
  S.scenario("Empty log and missing counts give different answers", options("empty"), async function (t) {
    t.equal(t.text(".events"), "No events.", "empty list");
    t.equal(t.text(".count"), "Loaded 0 of 0 events.", "empty total");
    t.host.sendResult("noCounts");
    await t.until(function () { return messages(t).length > 0; }, "rows without counts");
    t.check(t.text("#app").includes("Counts for this window are unavailable."), "missing counts explained");
    t.check(!chip(t, "category", "SECURITY") && !!chip(t, "severity", "LOW"), "only the filters backed by data");
    t.tap(older(t));
    await t.until(function () { return messages(t).length === 4; }, "page without counts");
    t.check(t.text("#app").includes("Counts for this window are unavailable."), "missing counts still explained after paging");
  });
  S.scenario("A log tool error shows the returned reason and preserves the page", options("first"), async function (t) {
    var error = t.sample.results.error;
    t.host.holdNextAnswer(); t.tap(older(t));
    await t.until(function () { return t.host.held(); }, "page request");
    var next = t.sample.tools.system_log(calls(t)[0].arguments);
    t.host.send({ jsonrpc:"2.0", id:t.fromView("tools/call")[0].id, result:Object.assign({}, error, { _meta:{ "unifi-network/view":next } }) });
    await t.until(function () { return !disabled(older(t)); }, "controls recover");
    t.equal(t.text("#status"), error.content[0].text, "tool error takes precedence over supplied rows");
    t.equal(messages(t).length, 3, "original rows retained");
    t.check(older(t).nextElementSibling.textContent === error.content[0].text, "reason beside Load older");
    t.host.send({ jsonrpc:"2.0", method:"ui/notifications/tool-result", params:Object.assign({}, error, { _meta:{ "unifi-network/view":next } }) });
    await t.until(function () { return t.text("#app") === error.content[0].text; }, "error on mount takes precedence over rows");
    t.host.sendResult("first"); await t.until(function () { return messages(t).length === 3; }, "replacement log");
    t.host.sendResult("error");
    await t.until(function () { return t.text("#app") === error.content[0].text; }, "initial error answer");
    t.check(!t.$("input, button, .events"), "an error answer has no log controls");
  });
  var waiting = Object.assign(options("first", { inputonly:true }), {
    clock:0.01, start:function (t) { return t.$("#app[aria-busy=true]") && t.fromView("ui/notifications/initialized").length; }
  });
  S.scenario("Waiting log announces a delay, then clears it on cancellation", waiting, async function (t) {
    t.equal(t.$$(".skeleton").length, 3, "three placeholder rows");
    t.check(t.text("#app").includes("Waiting for the answer…"), "loading sentence");
    await t.until(function () { return t.text("#status") === "Still waiting for the answer."; }, "delayed status");
    t.host.cancel("Stopped");
    await t.until(function () { return t.text("#app") === "The call was cancelled. Stopped"; }, "cancellation with reason");
    t.check(!t.text("#status") && !t.$("[aria-busy=true], .skeleton"), "the wait ended");
    t.host.sendResult("first");
    await t.until(function () { return messages(t).length === 3; }, "new result");
    t.host.request("ui/resource-teardown", {});
    await t.until(function () { return !t.text("#app") && !t.$("#app *"); }, "teardown clears controls and rows");
  });
  S.scenario("A refused log handshake points to the text answer", Object.assign(options("first", { initrefuse:true }), {
    start:function (t) { return t.fromView("ui/initialize").length; }
  }), function (t) {
    t.equal(t.text("#app"), "This view couldn't connect to Claude. The answer is in the text of this reply.", "connection failure");
    t.equal(calls(t).concat(context(t)), [], "no calls or context");
  });
  /* --- CSV (H35-H37) ------------------------------------------------------------------------------------------------ */

  var C = S.csv;
  var CSV_HEAD = ["Time", "UTC", "Severity", "Category", "Event", "Message"];
  function csvRows(items) { return items.map(function (e) { return [e.time, e.at, e.severity, e.category, e.event, e.message]; }); }
  function exportButton(t) { return t.button("Export CSV"); }
  function sentOut(t) { return t.fromView("ui/message").concat(t.fromView("ui/update-model-context"), t.fromView("tools/call"), t.fromView("ui/download-file")); }

  S.scenario("H35 Export CSV hands the host the loaded events as safe CSV, and only full screen", options("csv", { downloadFile: true }), async function (t) {
    var model = t.sample.results.csv, before = sentOut(t).length;
    t.check(!!exportButton(t) && !t.button("Copy CSV"), "Export CSV where the host saves files");
    t.tap(exportButton(t));
    await t.until(function () { return t.text("#status") === "Download started." && !disabled(exportButton(t)); }, "the host's answer");
    t.equal(C.downloads(t).length, 1, "one download");
    var file = C.file(t, 0);
    t.equal(file.uri, "file:///" + C.name("log", model.builtAt), "named for the kind and the time read, in UTC");
    t.equal(file.mimeType, "text/csv", "CSV");
    t.equal(file.text, C.build(t, CSV_HEAD, csvRows(model.items)), "every loaded event, byte for byte");
    C.safe(t, file.text, t.sample.csvCells, model.items.length + 1);
    t.check(file.text.indexOf("\"'=EVENT\"") > 0, "an event token is a cell like any other");
    t.equal(sentOut(t).length - before, 1, "the download is all that went out");
    t.equal(context(t).filter(function (s) { return s.indexOf("HYPERLINK") >= 0; }), [], "no cell reaches the model");
    t.host.display("inline");
    await t.until(function () { return t.doc().documentElement.dataset.display === "inline"; }, "the inline card");
    t.check(!exportButton(t) || exportButton(t).offsetParent === null, "no CSV control inline (D12)");
  });

  S.scenario("H35 the events opened in place have no CSV control (D12)", { sample: "csv", width: 320, flags: { max600: true, downloadFile: true } }, async function (t) {
    t.tap(t.button("Show all"));
    await t.until(function () { return t.$("input"); }, "the expanded list");
    t.check(!exportButton(t) || exportButton(t).offsetParent === null, "no Export CSV inline");
    t.check(!t.button("Copy CSV") || t.button("Copy CSV").offsetParent === null, "no Copy CSV inline");
  });

  S.scenario("H35 the export holds the events the find box leaves", options("csv", { downloadFile: true }), async function (t) {
    var model = t.sample.results.csv, find = t.$("input[type=search]") || t.$("input");
    t.type(find, "first", false);
    await t.until(function () { return rows(t).length === 3; }, "the three events the find box leaves");
    t.tap(exportButton(t));
    await t.until(function () { return t.text("#status") === "Download started."; }, "the host's answer");
    var kept = model.items.filter(function (e) { return /first/i.test(e.message); });
    t.equal(C.file(t, 0).text, C.build(t, CSV_HEAD, csvRows(kept)), "only those three");
    t.check(context(t).join("\n").indexOf("first") < 0, "the find box's text stays out of the model's context");
  });

  S.scenario("H36 the lock outlives a timeout until the host's late answer; isError says the download didn't finish", Object.assign(options("csv", { downloadFile: true, downloadnever: true }), { clock: 0.002 }), async function (t) {
    t.tap(exportButton(t));
    await t.until(function () { return C.downloads(t).length === 1; }, "the request");
    t.check(disabled(exportButton(t)), "locked while the host has not answered");
    t.tap(exportButton(t));
    await t.until(function () { return t.text("#status") === C.TIMED_OUT; }, "the timeout's sentence");
    t.check(disabled(exportButton(t)), "still locked after the timeout");
    t.tap(exportButton(t));
    await t.sleep(60);
    t.equal(C.downloads(t).length, 1, "no second request");
    t.flags.downloadnever = false;
    t.flags.downloaderror = true;
    t.host.send({ jsonrpc: "2.0", id: C.downloads(t)[0].id, result: {} });
    await t.until(function () { return !disabled(exportButton(t)); }, "the late answer frees it");
    t.tap(exportButton(t));
    await t.until(function () { return t.text("#status") === "The download didn't finish." && !disabled(exportButton(t)); }, "isError's sentence");
    t.equal(C.downloads(t).length, 2, "two requests in all");
  });

  S.scenario("H36 -32601 turns Export CSV into Copy CSV", options("csv", { downloadFile: true, downloadmissing: true }), async function (t) {
    t.tap(exportButton(t));
    await t.until(function () { return t.text("#status") === "This host can't save files here. Copy the CSV instead." && t.button("Copy CSV"); }, "the copy control");
    t.check(!exportButton(t), "Export CSV is gone");
  });

  S.scenario("H37b on the long log, each CSV sentence shows beside the control, in sight, and is read out once", options("many", { downloadFile: true, downloadmissing: true }), async function (t) {
    t.tap(exportButton(t));
    await t.until(function () { return t.text("#status") === "This host can't save files here. Copy the CSV instead." && t.button("Copy CSV"); }, "-32601's sentence");
    C.beside(t, "This host can't save files here. Copy the CSV instead.", t.button("Copy CSV"));
    C.clipboard(t, false);
    C.exec(t, false);
    t.tap(t.button("Copy CSV"));
    await t.until(function () { return t.text("#status") === "Press Ctrl+C (or Cmd+C) to copy."; }, "both refused: the user copies");
    C.beside(t, "Press Ctrl+C (or Cmd+C) to copy.", t.button("Copy CSV"));
  });

  S.scenario("H37 with no downloads, Copy CSV puts the same bytes on the clipboard and in a selected box", options("csv"), async function (t) {
    var model = t.sample.results.csv, before = sentOut(t).length;
    t.check(!!t.button("Copy CSV") && !exportButton(t), "only Copy CSV");
    var written = C.clipboard(t, true);
    t.tap(t.button("Copy CSV"));
    await t.until(function () { return t.text("#status") === "Copied to the clipboard."; }, "the clipboard's answer");
    var expected = C.build(t, CSV_HEAD, csvRows(model.items));
    expected = expected.slice(1); // the file's text without its BOM: the copy path is pasted, not opened as a file
    t.equal(written, [expected], "the clipboard gets the file's text without its BOM, CRLF included");
    var area = t.$("textarea.copy");
    t.check(!!area && !area.hidden && area.readOnly, "a read-only box shows the CSV");
    t.equal(area.value, C.value(expected), "the box holds the same text, as a box's value reads it");
    C.returned(t);
    t.equal(sentOut(t).length, before, "nothing went out");
    C.clipboard(t, false);
    var commands = C.exec(t, false);
    t.tap(t.button("Copy CSV"));
    await t.until(function () { return t.text("#status") === "Press Ctrl+C (or Cmd+C) to copy."; }, "both refused: the user copies");
    t.equal(commands, ["copy"], "the copy command was tried");
    t.check(C.selected(t, area), "still selected");
    t.type(t.$("input[type=search]") || t.$("input"), "first", false);
    await t.until(function () { return area.hidden; }, "the box to close once the events shown change");
  });

  /* Two loaded pages, the second repeating an id of the first: the file holds the five events the list shows, in its
     order, as read off the list itself, not the latest page alone. */
  S.scenario("H35 the export holds every loaded page, as the list shows it", options("first", { downloadFile: true }), async function (t) {
    t.tap(older(t));
    await t.until(function () { return rows(t).length === 5; }, "the second page, one repeat dropped");
    var shown = rows(t).map(function (li) {
      return Array.prototype.map.call(li.querySelectorAll(".meta span"), function (n) { return n.textContent; }).concat(li.querySelector(".message").textContent);
    });
    t.tap(exportButton(t));
    await t.until(function () { return t.text("#status") === "Download started."; }, "the host's answer");
    var lines = C.file(t, 0).text.split("\r\n");
    t.equal(lines.length, 7, "the header, five events and the end of the last row");
    shown.forEach(function (cells, i) {
      t.check(lines[i + 1].indexOf("\"" + cells[0] + "\",\"") === 0, "row " + (i + 1) + " starts with the time shown: " + cells[0]);
      t.check(lines[i + 1].indexOf(",\"" + cells.slice(2).join("\",\"") + "\"") > 0, "row " + (i + 1) + " ends with what the list shows: " + cells.slice(2).join(" | "));
    });
    t.equal(shown.map(function (c) { return c[4]; }), [0, 0, 2, 4, 5].map(function (i) { return "Example message " + i; }), "the list shows both pages");
  });

  S.scenario("H36 while the host has not answered a download, the page says what it waits for", options("csv", { downloadFile: true, downloadnever: true }), C.waits);
  S.scenario("H37 the copy left to the user is explained for a keyboard or a finger", options("csv"), C.byHand);
  S.scenario("H37 with no clipboard, the click copies at once, even where the host's frame reports no focus", options("csv"), async function (t) {
    C.clipboard(t, null);
    var commands = C.exec(t, true), doc = t.doc();
    doc.hasFocus = function () { return false; };
    try {
      t.tap(t.button("Copy CSV"));
      await t.until(function () { return t.text("#status") !== ""; }, "the answer");
      t.equal(commands, ["copy"], "the copy command, once");
      t.equal(t.text("#status"), "Copied to the clipboard.", "the user is told it is copied");
      C.returned(t);
    } finally { delete doc.hasFocus; }
  });

  S.scenario("H37 a late refusal keeps a selection the user narrowed in the box, and a keyboard the host took", options("csv"), async function (t) {
    var held = C.heldClipboard(t), commands = C.exec(t, true);
    t.tap(t.button("Copy CSV"));
    await t.until(function () { return held.written.length === 1 && C.selected(t, t.$("textarea.copy")); }, "the clipboard asked, the box selected");
    var area = t.$("textarea.copy");
    area.setSelectionRange(0, 4);
    held.reject(0);
    await t.until(function () { return t.text("#status") !== ""; }, "the refusal");
    t.equal(commands, [], "the copy command would copy only the user's four characters: not run");
    t.equal([area.selectionStart, area.selectionEnd], [0, 4], "the user's selection stays as they left it");
    t.equal(t.text("#status"), C.KEYS_ALL, "the user is told to copy it themselves");
    t.tap(t.button("Copy CSV"));
    await t.until(function () { return held.written.length === 2 && C.selected(t, t.$("textarea.copy")); }, "a second copy, all selected");
    var doc = t.doc();
    doc.hasFocus = function () { return false; };
    try {
      held.reject(1);
      await t.until(function () { return t.text("#status") !== ""; }, "the second refusal");
      t.equal(commands, [], "with the keyboard in the host, no copy command");
      t.equal(t.text("#status"), C.KEYS_ALL, "and the user is told to copy it themselves");
    } finally { delete doc.hasFocus; }
  });

  S.scenario("H37 a late answer from the clipboard acts only for the copy still showing, and keeps the user's focus", options("csv"), async function (t) {
    var held = C.heldClipboard(t), commands = C.exec(t, true), area = t.$("textarea.copy"), find = t.$("input[type=search]") || t.$("input");
    t.tap(t.button("Copy CSV"));
    await t.until(function () { return held.written.length === 1; }, "the clipboard asked");
    find.focus();
    t.type(find, "first", false);
    await t.until(function () { return area.hidden; }, "the box closes once the events shown change");
    held.reject(0);
    await t.sleep(60);
    t.equal(commands, [], "a refusal for a box that closed runs no copy command");
    t.equal(t.text("#status"), "", "and says nothing");
    t.check(t.doc().activeElement === find, "the find box keeps the focus");
    t.tap(t.button("Copy CSV"));
    await t.until(function () { return held.written.length === 2; }, "a copy of the events now shown");
    t.host.display("inline");
    await t.until(function () { return t.doc().documentElement.dataset.display === "inline"; }, "the inline card");
    t.host.display("fullscreen");
    await t.until(function () { return t.doc().documentElement.dataset.display === "fullscreen"; }, "full screen again");
    held.resolve(1);
    await t.sleep(60);
    t.equal(t.text("#status"), "", "a success for a copy made in an earlier full screen says nothing");
    t.tap(t.button("Copy CSV"));
    await t.until(function () { return held.written.length === 3; }, "a third copy");
    find.focus();
    held.reject(2);
    await t.until(function () { return t.text("#status") !== ""; }, "the current copy's refusal");
    t.equal(commands, [], "the copy command would copy the user's own selection: not run");
    t.check(t.doc().activeElement === find, "the find box keeps the focus");
    t.equal(t.text("#status"), C.KEYS_ALL, "the user is told to copy it themselves");
  });

  S.real("H37 a real Copy CSV click leaves the safe CSV selected when copying is refused", options("csv"), "click Copy CSV", async function (t) {
    var written = C.clipboard(t, false), commands = C.exec(t, false);
    t.prompt("click Copy CSV");
    await t.until(function () { return written.length > 0; }, "clipboard request", 60000);
    t.prompt(null);
    await t.until(function () { return !!t.text("#status"); }, "manual copy instructions");
    var area = t.$("textarea.copy"), model = t.sample.results.csv;
    t.equal(commands, ["copy"], "the command also got a chance");
    t.equal(written, [C.build(t, CSV_HEAD, csvRows(model.items)).slice(1)], "clipboard bytes");
    C.safe(t, written[0], t.sample.csvCells, model.items.length + 1, true);
    t.check(area.readOnly && C.selected(t, area) && area.value === C.value(written[0]), "all CSV ready to copy by hand");
    C.beside(t, "Press Ctrl+C (or Cmd+C) to copy.", t.button("Copy CSV"));
    t.equal(sentOut(t), [], "the copy stays local");
  });

  S.real("H36 a real click on Export CSV hands the host the file", options("csv", { downloadFile: true }), "click Export CSV", async function (t) {
    t.prompt("click Export CSV");
    await t.until(function () { return t.text("#status") === "Download started."; }, "the user's own export", 60000);
    t.prompt(null);
    t.equal(C.downloads(t).length, 1, "one download");
    t.equal(C.file(t, 0).text, C.build(t, CSV_HEAD, csvRows(t.sample.results.csv.items)), "the file");
  });

  S.real("H32 a real filter click and page keep the search in the tool call", options(), "click the SECURITY category, then Load older", async function (t) {
    t.prompt("click the SECURITY category");
    await t.until(function () { return context(t).length === 1; }, "real chip click", 60000);
    t.prompt("click Load older");
    await t.until(function () { return calls(t).length === 2 && !t.$("[aria-busy=true]") && disabled(older(t)); }, "real paging click", 60000);
    compareCall(t, 1, Object.assign({}, t.sample.results.first.query, { category: "SECURITY", page: 1 }));
    t.check(!context(t)[0].includes("Example message"), "free text stays out of context");
  });
})(window.SelfTest);

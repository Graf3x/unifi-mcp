/* The view-host's self-test (?selftest=1). Development only, never served. It plays the host over postMessage for each
   registered scenario, in a fresh frame each time, and asserts on the messages the view sent and on the frame's DOM;
   then it runs table cases on the bridge's pure functions (createApp.pure). Every scenario runs in both themes, unless
   ?theme= names one. The frames are sandboxed "allow-scripts allow-same-origin" so the test can read their DOM: that is
   for this page only, never for a host.

   Results: a table (scenario, theme, result, detail) and a summary line, also left in window.SELFTEST for a headless
   runner ({ done, passed, failed, manual, rows }). */
(function () {
  "use strict";
  var query = new URLSearchParams(location.search);
  if (query.get("selftest") !== "1") return;
  var view = query.get("view") || "device-diagnostics";
  var themes = query.get("theme") ? [query.get("theme")] : ["dark", "light"];
  var section = document.getElementById("selftest");
  section.hidden = false;

  var scenarios = [], manual = [], tables = [];
  /* A scripted check. options: { sample, width, flags }. fn(t) is async and calls t.check / t.equal. */
  function scenario(name, options, fn) { scenarios.push({ name: name, options: options, fn: fn }); }
  /* A check that needs eyes: listed, never run. */
  function byHand(name, why) { manual.push({ name: name, why: why }); }
  /* Table cases on one pure function: rows of [arguments, expected]. */
  function table(name, rows) { tables.push({ name: name, rows: rows }); }

  /* --- the run ----------------------------------------------------------------------------------------------------- */

  var results = { done: false, passed: 0, failed: 0, manual: 0, rows: [] };
  window.SELFTEST = results;
  var summary = document.createElement("p");
  summary.id = "summary";
  summary.textContent = "Self-test running…";
  var grid = document.createElement("table");
  var head = grid.createTHead().insertRow();
  ["Scenario", "Theme", "Result", "Detail"].forEach(function (h) { var th = document.createElement("th"); th.textContent = h; head.appendChild(th); });
  var body = grid.createTBody();
  var stage = document.createElement("div");
  section.appendChild(summary);
  section.appendChild(grid);
  section.appendChild(stage);

  function report(name, theme, outcome, detail) {
    results.rows.push({ name: name, theme: theme, result: outcome, detail: detail });
    if (outcome === "pass") results.passed++; else if (outcome === "fail") results.failed++; else results.manual++;
    var row = body.insertRow();
    [name, theme, outcome, detail].forEach(function (text, i) {
      var cell = row.insertCell();
      cell.textContent = text;
      if (i === 2) cell.className = outcome;
    });
  }

  /* An error recorder put first in the frame's head, so a script error or a rejected promise inside the view fails the
     scenario that caused it. Only the self-test's copy of the page carries it. */
  var RECORDER = "<script>window.__selftestErrors=[];window.addEventListener('error',function(e){__selftestErrors.push(String(e.message))});" +
    "window.addEventListener('unhandledrejection',function(e){__selftestErrors.push('unhandled rejection: '+String(e.reason&&e.reason.message||e.reason))});</" + "script>";
  function instrument(html) { return html.replace("<head>", function () { return "<head>" + RECORDER; }); }

  function sleep(ms) { return new Promise(function (resolve) { setTimeout(resolve, ms); }); }

  function runScenario(s, theme, html) {
    var frame = document.createElement("iframe");
    frame.setAttribute("sandbox", "allow-scripts allow-same-origin");
    frame.title = s.name;
    frame.style.width = (s.options.width || 760) + "px";
    frame.style.height = "80px";
    stage.textContent = "";
    stage.appendChild(frame);
    document.body.className = theme;
    var flags = { serverTools: true, refuse: false, down: false, textonly: false, nomessage: false, slow: false };
    Object.keys(s.options.flags || {}).forEach(function (k) { flags[k] = s.options.flags[k]; });
    var settings = { sample: s.options.sample, theme: theme, flags: flags };
    var host = ViewHost.Host(frame, view, function () { return settings; });
    var failures = [];

    var t = {
      theme: theme, other: theme === "dark" ? "light" : "dark", frame: frame, host: host, flags: flags, settings: settings,
      doc: function () { return frame.contentDocument; },
      $: function (selector) { return frame.contentDocument.querySelector(selector); },
      $$: function (selector) { return Array.prototype.slice.call(frame.contentDocument.querySelectorAll(selector)); },
      text: function (selector) { var n = frame.contentDocument.querySelector(selector); return n ? n.textContent : null; },
      sleep: sleep,
      /* Messages from the view, optionally one method's only. */
      fromView: function (method) {
        return host.log.filter(function (e) { return e.direction === "in" && (!method || e.message.method === method); }).map(function (e) { return e.message; });
      },
      until: function (predicate, what, ms) {
        var deadline = Date.now() + (ms || 4000);
        return new Promise(function (resolve, reject) {
          (function poll() {
            var ok = false;
            try { ok = predicate(); } catch (e) { ok = false; }
            if (ok) return resolve();
            if (Date.now() > deadline) return reject(new Error("timed out waiting for " + what));
            setTimeout(poll, 20);
          })();
        });
      },
      check: function (ok, what) { if (!ok) failures.push(what); },
      equal: function (actual, expected, what) {
        var a = JSON.stringify(actual), e = JSON.stringify(expected);
        if (a !== e) failures.push(what + ": expected " + e + ", got " + a);
      },
      button: function (label) {
        return t.$$("button").filter(function (b) { return b.textContent.trim() === label; })[0] || null;
      },
      port: function (index) {
        return t.$$("button.port").filter(function (b) { return (b.getAttribute("aria-label") || "").indexOf("Port " + index + ",") === 0; })[0] || null;
      },
    };

    host.load(instrument(html));
    return t.until(function () { return t.fromView("ui/notifications/initialized").length === 1 && t.$("#app") && !t.text("#app").match(/^Waiting/); }, "the view to show its first result")
      .then(function () { return sleep(150); }) // messages the first render posted are delivered asynchronously
      .then(function () { return s.fn(t); })
      .then(function () {}, function (error) { failures.push(error && error.message ? error.message : String(error)); })
      .then(function () {
        var errors = (frame.contentWindow && frame.contentWindow.__selftestErrors) || [];
        errors.forEach(function (e) { failures.push("error in the view: " + e); });
        host.dispose();
        report(s.name, theme, failures.length === 0 ? "pass" : "fail", failures.length === 0 ? "" : failures.join("; "));
      });
  }

  function runTables(bridge) {
    var createApp;
    try { createApp = new Function(bridge + "\nreturn createApp;")(); }
    catch (e) { return report("bridge evaluates", "-", "fail", String(e && e.message || e)); }
    report("bridge evaluates; createApp.pure is an object", "-", createApp && createApp.pure && typeof createApp.pure === "object" ? "pass" : "fail", "");
    var pure = createApp.pure || {};
    var names = Object.keys(pure);
    tables.forEach(function (tb) {
      var fn = pure[tb.name];
      if (typeof fn !== "function") return report("table: " + tb.name, "-", "fail", "createApp.pure." + tb.name + " is missing");
      var bad = [];
      tb.rows.forEach(function (row, i) {
        var got;
        try { got = fn.apply(null, row[0]); } catch (e) { got = "threw " + e.message; }
        if (JSON.stringify(got) !== JSON.stringify(row[1])) bad.push("#" + i + " " + JSON.stringify(row[0]) + " -> " + JSON.stringify(got) + ", expected " + JSON.stringify(row[1]));
      });
      report("table: " + tb.name + " (" + tb.rows.length + " cases)", "-", bad.length === 0 ? "pass" : "fail", bad.join("; "));
    });
    var untested = names.filter(function (n) { return !tables.some(function (tb) { return tb.name === n; }); });
    report("every pure function has table cases", "-", untested.length === 0 ? "pass" : "fail",
      names.length === 0 ? "createApp.pure is empty in this phase" : untested.length ? "no cases for " + untested.join(", ") : names.join(", "));
  }

  function runSplice(bridge) {
    var refused = [0, 2].map(function (n) {
      var page = "<script>\n" + new Array(n + 1).join(ViewHost.MARKER + "\n") + "</script>";
      try { ViewHost.splice(page, bridge); return false; } catch (e) { return /exactly one bridge marker/.test(e.message); }
    });
    report("the host refuses a page without exactly one marker", "-", refused[0] && refused[1] ? "pass" : "fail", refused[0] && refused[1] ? "" : "zero: " + refused[0] + ", two: " + refused[1]);
    var dollar = ViewHost.splice("a" + ViewHost.MARKER + "b", "x$&y$'z");
    report("the host splices the bridge as it is", "-", dollar === "ax$&y$'zb" ? "pass" : "fail", dollar === "ax$&y$'zb" ? "" : dollar);
    report("the bridge never closes its script", "-", /<\/script/i.test(bridge) ? "fail" : "pass", "");
  }

  function run() {
    var html, bridge;
    Promise.all([ViewHost.readPage(view), ViewHost.readBridge()]).then(function (parts) {
      html = parts[0];
      bridge = parts[1];
      runSplice(bridge);
      runTables(bridge);
      var chain = Promise.resolve();
      themes.forEach(function (theme) {
        scenarios.forEach(function (s) { chain = chain.then(function () { return runScenario(s, theme, html); }); });
      });
      return chain;
    }).then(function () {
      manual.forEach(function (m) { report(m.name, "both", "manual", m.why); });
    }, function (error) {
      report("read the view and the bridge", "-", "fail", error.message + " Serve the repository root over HTTP (any static file server).");
    }).then(function () {
      results.done = true;
      summary.textContent = "Self-test " + (results.failed === 0 ? "PASSED" : "FAILED") + ": " + results.passed + " passed, " +
        results.failed + " failed, " + results.manual + " manual (" + view + ", " + themes.join(" and ") + ").";
      document.title = (results.failed === 0 ? "PASS " : "FAIL ") + results.passed + "/" + (results.passed + results.failed) + " view self-test";
    });
  }

  /* --- scenarios: device-diagnostics (the faceplate plan's H1-H11, where they can be scripted) ------------------- */

  if (view === "device-diagnostics") {
    var CORE = "aa:00:00:00:00:03", RACK = "aa:00:00:00:00:05", FLEX = "aa:00:00:00:00:06";
    var GROUNDS = { dark: "rgb(15, 19, 24)", light: "rgb(246, 248, 250)" };
    var tileNamed = function (t, name) { return t.$$(".tile").filter(function (b) { var n = b.querySelector(".name"); return n && n.textContent === name; })[0] || null; };
    var dd = function (t, term) {
      var dts = t.$$(".facts dt");
      for (var i = 0; i < dts.length; i++) if (dts[i].textContent === term) return dts[i].nextElementSibling.textContent;
      return null;
    };

    scenario("H1 devices: tiles, offline first, marks; handshake order; the frame grows", { sample: "devices" }, function (t) {
      // The first report can come before the result is drawn; wait for the one that measures the tiles.
      var grown = function () { var s = t.fromView("ui/notifications/size-changed"); return s.length > 0 && s[s.length - 1].params.height > 80; };
      return t.until(grown, "a size-changed above 80 px").then(function () { return t.sleep(100); }).then(function () {
        var tiles = t.$$(".tile");
        t.equal(tiles.length, 7, "tiles");
        t.equal(tiles[0].querySelector(".name").textContent, "Garage AP", "first tile");
        t.check(tiles[0].querySelector(".bad") && tiles[0].querySelector(".bad").textContent === "offline", "the offline tile is marked offline");
        t.check(tileNamed(t, "Core Switch").querySelector(".chip.update"), "Core Switch carries the update mark");
        t.equal(tileNamed(t, "Rack Switch").querySelectorAll(".chip.issue").length, 3, "Rack Switch issue chips");
        var methods = t.fromView().map(function (m) { return m.method; });
        t.equal(methods.slice(0, 3), ["ui/initialize", "ui/notifications/initialized", "ui/notifications/size-changed"], "first messages from the view");
        var init = t.fromView("ui/initialize")[0].params;
        t.equal(init.protocolVersion, "2026-01-26", "protocolVersion");
        t.equal(init.appInfo, { name: "unifi-device-diagnostics", version: "1" }, "appInfo");
        var size = t.fromView("ui/notifications/size-changed");
        var last = size[size.length - 1].params;
        t.equal(Object.keys(last), ["height"], "size-changed carries height only");
        t.check(last.height > 80, "the reported height exceeds the starting frame (" + last.height + ")");
        t.equal(t.frame.style.height, Math.max(40, last.height) + "px", "the frame took the reported height");
        t.equal(t.fromView("tools/call").length + t.fromView("ui/message").length + t.fromView("ui/update-model-context").length, 0, "no call or message on mount");
      });
    });

    scenario("H2 a tile opens its device with one tools/call; Back returns with none", { sample: "devices" }, function (t) {
      tileNamed(t, "Core Switch").click();
      return t.until(function () { return t.text("h1") === "Core Switch"; }, "the Core Switch header").then(function () {
        var calls = t.fromView("tools/call");
        t.equal(calls.length, 1, "tools/call count");
        t.equal(calls[0].params, { name: "device_diagnostics_faq", arguments: { device: CORE } }, "tools/call params");
        t.equal(t.fromView("ui/message").length, 0, "ui/message count");
        t.button("Back").click();
        return t.until(function () { return t.$$(".tile").length === 7 && t.fromView("ui/update-model-context").length === 2; }, "the tiles again");
      }).then(function () {
        t.equal(t.fromView("tools/call").length, 1, "tools/call count after Back");
        t.equal(t.fromView("ui/update-model-context").slice(-1)[0].params.content[0].text,
          "The user is looking at the device list in the device diagnostics view.", "context after Back");
      });
    });

    scenario("H3 message: the sentence and two candidates; a candidate opens like a tile", { sample: "message" }, function (t) {
      t.equal(t.text(".sentence"), "'switch' matches 2 devices; use the IP or MAC.", "sentence");
      t.equal(t.$$(".tile").length, 2, "candidate tiles");
      tileNamed(t, "Rack Switch").click();
      return t.until(function () { return t.text("h1") === "Rack Switch"; }, "the Rack Switch header").then(function () {
        t.equal(t.fromView("tools/call").map(function (m) { return m.params.arguments.device; }), [RACK], "tools/call");
        t.equal(t.fromView("ui/message").length, 0, "ui/message count");
      });
    });

    scenario("H3 messageOnly: the sentence alone", { sample: "messageOnly" }, function (t) {
      t.equal(t.text(".sentence"), "No device matches 'toaster'. Devices: Garage AP, Core Switch, Gateway, Hall AP.", "sentence");
      t.equal(t.$$(".tile").length, 0, "tiles");
      return Promise.resolve();
    });

    scenario("H4 text-only result: the text in place of the view, no error", { sample: "devices", flags: { textonly: true } }, function (t) {
      t.equal(t.text("#app pre"), "(the markdown answer for a 'devices' result)", "text shown");
      t.equal(t.$$(".tile").length, 0, "tiles");
      return Promise.resolve();
    });

    scenario("H5 console down, then refused: the screen stays, the status line says why", { sample: "devices" }, function (t) {
      tileNamed(t, "Core Switch").click();
      return t.until(function () { return t.text("h1") === "Core Switch"; }, "Core Switch").then(function () {
        t.flags.down = true;
        t.button("Back").click();
        tileNamed(t, "Core Switch").click();
        return t.until(function () { return !t.$("#status").hidden; }, "the status line");
      }).then(function () {
        t.equal(t.$$(".tile").length, 7, "the tiles stay");
        t.equal(t.text("#status"), "The console answered 503 to GET /api/s/default/stat/device: service unavailable", "status (down)");
        t.flags.down = false;
        t.flags.refuse = true;
        tileNamed(t, "Desk Switch").click();
        return t.until(function () { return /declined/.test(t.text("#status")); }, "the refusal");
      }).then(function () {
        t.equal(t.$$(".tile").length, 7, "the tiles stay after a refusal");
        t.equal(t.text("#status"), "Could not refresh: The user declined the tool call.", "status (refused)");
        t.check(t.$$(".tile").every(function (b) { return !b.disabled; }), "every tile is enabled again");
      });
    });

    scenario("serverTools not offered: tools/call is refused with -32601 and the screen stays", { sample: "devices", flags: { serverTools: false } }, function (t) {
      tileNamed(t, "Core Switch").click();
      return t.until(function () { return !t.$("#status").hidden; }, "the status line").then(function () {
        t.equal(t.$$(".tile").length, 7, "the tiles stay");
        t.equal(t.text("#status"), "Could not refresh: Method not found.", "status");
      });
    });

    scenario("H6 theme: the host's theme and font apply, and a change re-colours without a reload", { sample: "core" }, function (t) {
      var root = t.doc().documentElement, body = t.doc().body;
      t.equal(root.getAttribute("data-theme"), t.theme, "data-theme on mount");
      t.equal(getComputedStyle(body).backgroundColor, GROUNDS[t.theme], "ground on mount");
      t.check(/Georgia/.test(getComputedStyle(body).fontFamily), "the host's --font-sans applies (" + getComputedStyle(body).fontFamily + ")");
      var doc = t.doc();
      t.host.themeChanged(t.other);
      return t.until(function () { return root.getAttribute("data-theme") === t.other; }, "the theme to change").then(function () {
        t.equal(getComputedStyle(body).backgroundColor, GROUNDS[t.other], "ground after the change");
        t.check(t.doc() === doc, "the page did not reload");
        t.check(/Georgia/.test(getComputedStyle(body).fontFamily), "the font survives the change");
      });
    });

    scenario("H7 core: blocks, looks and marks, port 2 selected, its panel, context per selection", { sample: "core" }, function (t) {
      var blocks = t.$$(".face .block");
      t.equal(blocks.map(function (b) { return b.querySelectorAll("button.port").length; }), [12, 12, 2], "ports per block");
      t.check(blocks[2].classList.contains("others"), "the SFP group stands apart");
      var p2 = t.port(2), p5 = t.port(5), p11 = t.port(11), p20 = t.port(20);
      t.check(p2.classList.contains("look-fault") && p2.querySelector(".mark").textContent === "!", "port 2 is a fault with !");
      t.check(p5.classList.contains("look-slow") && p5.querySelector(".mark").textContent === "~", "port 5 is slow with ~");
      t.check(p11.classList.contains("look-up") && !p11.querySelector(".mark"), "port 11 is up, unmarked");
      t.check(p20.classList.contains("look-off"), "port 20 is disabled");
      t.equal(t.$$("button.port.poe").map(function (b) { return b.textContent; }), ["1", "7", "13"], "PoE bars");
      t.equal(p2.getAttribute("aria-pressed"), "true", "port 2 selected on load");
      t.equal(p2.getAttribute("aria-label"), "Port 2, NAS, up, errors, flapping, half duplex, slow link", "port 2 label");
      t.equal(t.text(".panel h2"), "Port 2 · NAS", "panel title");
      t.equal(dd(t, "Link"), "100 Mb, half duplex (port can do 1 GbE)", "panel link");
      t.equal(dd(t, "Errors"), "1,532 received, 0 sent", "panel errors");
      t.check(/^Counters run since the device restarted, 2 d 0 h ago\.$/.test(t.text(".panel .small")), "the counters line");
      t.check(/suspect the cable/.test(t.text(".panel .note")), "the note");
      t.equal(t.$$(".legend > span").length, 6, "legend entries");
      var context = t.fromView("ui/update-model-context");
      t.equal(context.length, 1, "context on open");
      t.equal(context[0].params, { content: [{ type: "text", text: "The user is looking at Core Switch (aa:00:00:00:00:03) in the device diagnostics view, port 2 (\"NAS\"; up; errors, flapping, half duplex, slow link)." }] }, "context text");
      p5.click();
      t.equal(p5.getAttribute("aria-pressed"), "true", "port 5 selected");
      t.equal(p2.getAttribute("aria-pressed"), "false", "port 2 no longer selected");
      t.check(t.$$("button.port").every(function (b) { return b.tabIndex === 0; }), "every port is in the tab order");
      return t.until(function () { return t.fromView("ui/update-model-context").length >= 2; }, "the context for port 5").then(function () {
        return t.sleep(100);
      }).then(function () {
        var all = t.fromView("ui/update-model-context");
        t.equal(all.length, 2, "one context per selection");
        t.check(/port 5 \("Printer"; up; slow link\)\.$/.test(all[1].params.content[0].text), "context names port 5");
      });
    });

    scenario("H8 big at 320 px: no sideways scroll, 52 ports", { sample: "big", width: 320 }, function (t) {
      return t.until(function () { return t.fromView("ui/notifications/size-changed").length > 0; }, "size-changed").then(function () {
        var root = t.doc().documentElement;
        t.check(root.scrollWidth <= root.clientWidth, "no sideways scroll (" + root.scrollWidth + " > " + root.clientWidth + ")");
        t.equal(t.$$("button.port").length, 52, "ports");
        t.check(t.$$("button.port").every(function (b) { return b.offsetWidth > 0 && b.offsetHeight > 0; }), "every port is drawn");
        t.check(t.$$(".chips .chip.issue").some(function (c) { return c.textContent === "overheating"; }), "overheating stays on the device's screen");
      });
    });

    scenario("H8 flex: one row of five", { sample: "flex" }, function (t) {
      var blocks = t.$$(".face .block");
      t.equal(blocks.length, 1, "blocks");
      t.check(blocks[0].classList.contains("row"), "the block is one row");
      t.equal(blocks[0].querySelectorAll("button.port").length, 5, "ports");
      return Promise.resolve();
    });

    scenario("H8 gateway: header only", { sample: "gateway" }, function (t) {
      t.equal(t.text("h1"), "Gateway", "header");
      t.equal([t.$(".face"), t.$(".legend"), t.$(".panel")], [null, null, null], "no faceplate, legend or panel");
      t.equal(t.fromView("ui/update-model-context").map(function (m) { return m.params.content[0].text; }),
        ["The user is looking at Gateway (aa:00:00:00:00:04) in the device diagnostics view."], "context");
      return Promise.resolve();
    });

    scenario("H9 hostile: names are text; the messages carry the MAC and the exact question", { sample: "hostile" }, function (t) {
      t.equal(dd(t, "Connected"), "<img src=x onerror=alert(1)>", "the client's name as literal text");
      t.equal(t.$$("img").length + t.$$("b").length, 0, "no markup from a name");
      t.button("Trace its path").click();
      t.button("Ask Claude why").click();
      return t.until(function () { return t.fromView("ui/message").length === 2; }, "two ui/message").then(function () {
        var sent = t.fromView("ui/message").map(function (m) { return m.params; });
        t.equal(sent[0], { role: "user", content: [{ type: "text", text: "Trace the network path of the client with MAC cc:00:00:00:00:09." }] }, "trace message");
        t.equal(sent[1].content[0].text, "Why is port 1 (\"a|b\") on Lab Switch (aa:00:00:00:00:07) flagged slow link? It is linked at 100 Mb full duplex, port maximum 1000 Mb, with 0 receive errors, 0 send errors, 0 drops and 0 link downs since the device restarted. What is the likely cause?", "why message");
        t.check(sent.every(function (m) { return !/img|onerror/.test(m.content[0].text); }), "no client name in a message");
        t.port(2).click();
        t.equal(dd(t, "Connected"), "\"; alert(1); //", "another hostile name as text");
      });
    });

    scenario("H9 a refused ui/message says so in the status line", { sample: "hostile", flags: { nomessage: true } }, function (t) {
      t.button("Ask Claude why").click();
      return t.until(function () { return !t.$("#status").hidden; }, "the status line").then(function () {
        t.equal(t.text("#status"), "Claude did not take the message.", "status");
      });
    });

    scenario("H10 Refresh: one tools/call, locked for 10 s, the selected port kept; hovering sends nothing", { sample: "core" }, function (t) {
      var before;
      t.port(5).click();
      return t.until(function () { return t.fromView("ui/update-model-context").length === 2; }, "the context for port 5").then(function () {
        before = t.fromView().length;
        ["mouseover", "mouseenter", "mousemove"].forEach(function (type) { t.port(7).dispatchEvent(new MouseEvent(type, { bubbles: true })); });
        return t.sleep(200);
      }).then(function () {
        t.equal(t.fromView().length, before, "hovering sends nothing");
        t.$("#refresh").click();
        t.check(t.$("#refresh").disabled, "Refresh is disabled at once");
        return t.until(function () { return t.fromView("tools/call").length === 1 && t.fromView("ui/update-model-context").length === 3; }, "the refreshed device");
      }).then(function () {
        t.equal(t.fromView("tools/call")[0].params.arguments, { device: CORE }, "tools/call arguments");
        t.equal(t.port(5).getAttribute("aria-pressed"), "true", "port 5 still selected");
        t.check(t.$("#refresh").disabled, "Refresh is still disabled after the answer");
        return t.sleep(9000);
      }).then(function () {
        t.check(t.$("#refresh").disabled, "Refresh is still disabled 9 s later");
        return t.until(function () { return !t.$("#refresh").disabled; }, "Refresh to come back", 3000);
      }).then(function () {
        t.equal(t.fromView("tools/call").length, 1, "tools/call count");
      });
    });

    scenario("H11 port 23: five names then +2 more, no trace; an unflagged port has no question and no note", { sample: "core" }, function (t) {
      t.port(23).click();
      t.equal(dd(t, "Connected"), "console, receiver, set-top box, speaker, tv +2 more", "connected");
      t.equal(t.button("Trace its path"), null, "no trace for seven");
      t.equal(t.button("Ask Claude why"), null, "no question on an unflagged port");
      t.port(1).click();
      t.equal(t.button("Ask Claude why"), null, "no question on port 1");
      t.equal(t.$(".panel .note"), null, "no note on port 1");
      t.equal(t.button("Trace its path"), null, "no trace for a device");
      return Promise.resolve();
    });

    scenario("a slow answer the user moved on from is dropped", { sample: "devices", flags: { slow: true } }, function (t) {
      tileNamed(t, "Core Switch").click(); // answered in 3 s
      t.flags.slow = false;
      tileNamed(t, "Desk Switch").click(); // answered at once
      return t.until(function () { return t.text("h1") === "Desk Switch"; }, "Desk Switch").then(function () {
        return t.until(function () { return t.host.log.filter(function (e) { return e.direction === "out" && e.message.result && e.message.id === t.fromView("tools/call")[0].id; }).length === 1; }, "the slow answer", 5000);
      }).then(function () { return t.sleep(100); }).then(function () {
        t.equal(t.text("h1"), "Desk Switch", "the screen stays on the device the user moved to");
        t.equal(t.fromView("tools/call").map(function (m) { return m.params.arguments.device; }), [CORE, FLEX], "calls");
      });
    });

    byHand("H6 the theme blend and colours look right in each theme", "needs eyes: open the host page and switch the theme");
    byHand("H7 Tab reaches every port; Enter and Space select", "needs a real keyboard: synthetic key events do not activate buttons");
    byHand("H7 the port 2 panel matches the spec's sketch", "needs eyes");
    byHand("H8 blocks wrap cleanly at 320 px", "needs eyes (the scripted check covers scroll width and that every port is drawn)");
  }

  run();
})();

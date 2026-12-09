/* Self-test scenarios for the device diagnostics view (the faceplate plan's H1-H11, where they can be scripted, and the
   MCP Apps plan's H12-H18 from P3a), loaded by selftest.js for ?selftest=1&view=device-diagnostics.

   The host declares nothing by default (D10), so a scenario that clicks through to the console, asks Claude or tells
   the model names what the host offers (ALL, or caps({...}) for less). Clicks that may reach the model go through
   t.tap, t.key or t.activate, whose events the runner's copy of the bridge takes as the user's; it ignores a bare
   click(), and under { trusted: true } (the bridge as served) it ignores them all. The S.real scenarios at the end prove
   the served bridge with real input. */
(function (S) {
  "use strict";
  var CORE = "aa:00:00:00:00:03", RACK = "aa:00:00:00:00:05", FLEX = "aa:00:00:00:00:06";
  var GROUNDS = { dark: "rgb(15, 19, 24)", light: "rgb(246, 248, 250)" };
  var CANT = "This host can't fetch more here; ask Claude.";
  var FAILED = "This view couldn't connect to Claude. The answer is in the text of this reply.";
  var TIMED_OUT = "No answer in 60 seconds. Try again.";
  var FAST = 0.01; // the clock hook: the bridge's 60 s become 0.6 s, its 15 s 0.15 s
  var NOTHING_SENT = "Nothing was sent to Claude.";
  var WAITING = "Waiting for the answer…";
  // A self-test entry put first in the bridge's COMPAT table, whatever entries the table already holds.
  function compat(entry) { return [["var COMPAT = {\n", "var COMPAT = {\n  " + entry + ",\n"]]; }
  function replies(t) { return t.fromView().filter(function (m) { return m.method === undefined; }); }
  var VALID_INIT = { protocolVersion: "2026-01-26", hostInfo: { name: "view-host", version: "0" }, hostCapabilities: { serverTools: {}, message: { text: {} }, updateModelContext: { text: {} } }, hostContext: {} };
  function initSent(t) { return t.fromView("ui/initialize").length === 1; }

  var ALL = { serverTools: true, message: true, updateModelContext: true };
  function caps(over) {
    var f = {};
    Object.keys(ALL).forEach(function (k) { f[k] = ALL[k]; });
    Object.keys(over || {}).forEach(function (k) { f[k] = over[k]; });
    return f;
  }

  function tileNamed(t, name) { return t.$$(".tile").filter(function (b) { var n = b.querySelector(".name"); return n && n.textContent === name; })[0] || null; }
  function dd(t, term) {
    var dts = t.$$(".facts dt");
    for (var i = 0; i < dts.length; i++) if (dts[i].textContent === term) return dts[i].nextElementSibling.textContent;
    return null;
  }
  function contexts(t) { return t.fromView("ui/update-model-context").map(function (m) { return m.params.content[0].text; }); }
  function notSize(m) { return m.method !== "ui/notifications/size-changed"; }
  function skeletonUp(t) { return !!t.$(".skeleton"); }

  /* --- the faceplate plan's H1-H11 ------------------------------------------------------------------------------- */

  S.scenario("H1 devices: tiles in the server's order, marks; handshake order; the frame grows", { sample: "devices", flags: ALL }, function (t) {
    // The first report can come before the result is drawn; wait for the one that measures the tiles.
    var grown = function () { var s = t.fromView("ui/notifications/size-changed"); return s.length > 0 && s[s.length - 1].params.height > 80; };
    return t.until(grown, "a size-changed above 80 px").then(function () { return t.sleep(100); }).then(function () {
      var tiles = t.$$(".tile");
      t.equal(tiles.map(function (b) { return b.querySelector(".name").textContent; }),
        t.sample.results.devices.devices.map(function (d) { return d.name; }), "tiles, in the order the server gave");
      t.check(tiles.every(function (b) { return b.tagName === "BUTTON"; }), "every tile is a button when the host serves tool calls");
      t.equal(t.$(".cant"), null, "no can't-fetch sentence");
      t.check(tileNamed(t, "Garage AP").querySelector(".bad") && tileNamed(t, "Garage AP").querySelector(".bad").textContent === "offline", "the offline tile is marked offline");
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

  S.scenario("H2 a tile opens its device with one tools/call; Back returns with none", { sample: "devices", flags: ALL }, function (t) {
    t.tap(tileNamed(t, "Core Switch"));
    return t.until(function () { return t.text("h1") === "Core Switch"; }, "the Core Switch header").then(function () {
      var calls = t.fromView("tools/call");
      t.equal(calls.length, 1, "tools/call count");
      t.equal(calls[0].params, { name: "device_diagnostics_faq", arguments: { device: CORE } }, "tools/call params");
      t.equal(t.fromView("ui/message").length, 0, "ui/message count");
      t.tap(t.button("Back"));
      return t.until(function () { return t.$$(".tile").length === 7 && t.fromView("ui/update-model-context").length === 2; }, "the tiles again");
    }).then(function () {
      t.equal(t.fromView("tools/call").length, 1, "tools/call count after Back");
      t.equal(contexts(t).slice(-1)[0], "The user is looking at the device list in the device diagnostics view.", "context after Back");
    });
  });

  S.scenario("H3 message: the sentence and two candidates; a candidate opens like a tile", { sample: "message", flags: ALL }, function (t) {
    t.equal(t.text(".sentence"), "'switch' matches 2 devices; use the IP or MAC.", "sentence");
    t.equal(t.$$(".tile").length, 2, "candidate tiles");
    t.tap(tileNamed(t, "Rack Switch"));
    return t.until(function () { return t.text("h1") === "Rack Switch"; }, "the Rack Switch header").then(function () {
      t.equal(t.fromView("tools/call").map(function (m) { return m.params.arguments.device; }), [RACK], "tools/call");
      t.equal(t.fromView("ui/message").length, 0, "ui/message count");
      return t.until(function () { return contexts(t).length === 1; }, "the candidate's context");
    }).then(function () {
      t.check(/^The user is looking at Rack Switch \(aa:00:00:00:00:05\) in the device diagnostics view, port 31 /.test(contexts(t)[0]), "a candidate click announces (" + contexts(t)[0] + ")");
    });
  });

  S.scenario("H3 messageOnly: the sentence alone", { sample: "messageOnly", flags: ALL }, function (t) {
    t.equal(t.text(".sentence"), "No device matches 'toaster'. Devices: Garage AP, Core Switch, Gateway, Hall AP.", "sentence");
    t.equal(t.$$(".tile").length, 0, "tiles");
    return Promise.resolve();
  });

  S.scenario("H4 text-only result: the text in place of the view, no error", { sample: "devices", flags: caps({ textonly: true }) }, function (t) {
    t.equal(t.text("#app pre"), "(the markdown answer for a 'devices' result)", "text shown");
    t.equal(t.$$(".tile").length, 0, "tiles");
    return Promise.resolve();
  });

  S.scenario("H5 console down, then refused: the screen stays, the status line says why", { sample: "devices", flags: ALL }, function (t) {
    t.tap(tileNamed(t, "Core Switch"));
    return t.until(function () { return t.text("h1") === "Core Switch"; }, "Core Switch").then(function () {
      t.flags.down = true;
      t.tap(t.button("Back"));
      t.tap(tileNamed(t, "Core Switch"));
      return t.until(function () { return !t.$("#status").hidden; }, "the status line");
    }).then(function () {
      t.equal(t.$$(".tile").length, 7, "the tiles stay");
      t.equal(t.text("#status"), "The console answered 503 to GET /api/s/default/stat/device: service unavailable", "status (down)");
      t.flags.down = false;
      t.flags.refuse = true;
      t.tap(tileNamed(t, "Desk Switch"));
      return t.until(function () { return /declined/.test(t.text("#status")); }, "the refusal");
    }).then(function () {
      t.equal(t.$$(".tile").length, 7, "the tiles stay after a refusal");
      t.equal(t.text("#status"), "Could not refresh: The user declined the tool call.", "status (refused)");
      t.check(t.$$(".tile").every(function (b) { return !b.disabled; }), "every tile is enabled again");
    });
  });

  S.scenario("the host declares nothing by default and answers -32601 to what it does not offer", { sample: "devices" }, function (t) {
    var init = t.answerTo(t.fromView("ui/initialize")[0].id).result;
    t.equal(init.hostCapabilities, {}, "no capability declared by default");
    t.equal(init.hostInfo, { name: "view-host", version: "0" }, "hostInfo");
    t.equal(init.hostContext.availableDisplayModes, undefined, "no display modes by default");
    ["tools/call", "ui/message", "ui/update-model-context", "ui/download-file", "ui/request-display-mode"].forEach(function (method, i) {
      t.postFromView({ jsonrpc: "2.0", id: 9100 + i, method: method, params: method === "tools/call" ? { name: "device_diagnostics_faq", arguments: {} } : {} });
    });
    return t.until(function () { return [0, 1, 2, 3, 4].every(function (i) { return t.answerTo(9100 + i); }); }, "five answers").then(function () {
      t.equal([0, 1, 2, 3, 4].map(function (i) { var a = t.answerTo(9100 + i); return a.error && a.error.code; }), [-32601, -32601, -32601, -32601, -32601], "each refused with -32601");
    });
  });

  S.scenario("the host serves only what it offers: other tools refused, unknown methods -32601, ping answered", { sample: "devices", flags: caps({ downloadFile: true, fullscreen: true }) }, function (t) {
    var init = t.answerTo(t.fromView("ui/initialize")[0].id).result;
    t.equal(init.hostCapabilities, { serverTools: {}, message: { text: {} }, updateModelContext: { text: {} }, downloadFile: {} }, "the capabilities offered");
    t.equal(init.hostContext.availableDisplayModes, ["fullscreen"], "the display modes offered");
    t.postFromView({ jsonrpc: "2.0", id: 9001, method: "tools/call", params: { name: "delete_network", arguments: {} } });
    t.postFromView({ jsonrpc: "2.0", id: 9002, method: "tools/call", params: { name: "device_diagnostics_faq", arguments: { device: FLEX } } });
    t.postFromView({ jsonrpc: "2.0", id: 9003, method: "ui/open-link", params: { url: "about:blank" } });
    t.postFromView({ jsonrpc: "2.0", id: 9004, method: "ping" });
    t.postFromView({ jsonrpc: "2.0", id: 9005, method: "ui/request-display-mode", params: { mode: "fullscreen" } });
    return t.until(function () { return [9001, 9002, 9003, 9004, 9005].every(function (id) { return t.answerTo(id); }); }, "five answers").then(function () {
      var refused = t.answerTo(9001);
      t.equal(refused.error && refused.error.code, -32000, "a tool not open to the view is refused");
      t.check(refused.result === undefined && /delete_network/.test(refused.error.message), "the refusal names the tool (" + JSON.stringify(refused) + ")");
      t.equal(t.answerTo(9002).result._meta["unifi-network/view"].device.name, "Desk Switch", "the view's own tool is answered");
      t.equal(t.answerTo(9003).error && t.answerTo(9003).error.code, -32601, "a method the host does not serve");
      t.equal(t.answerTo(9004).result, {}, "ping");
      t.equal(t.answerTo(9005).result, { mode: "fullscreen" }, "a display mode on offer");
      t.equal(t.$$(".tile").length, 7, "the screen is untouched");
    });
  });

  S.scenario("H6 theme: the host's theme and font apply, and a change re-colours without a reload", { sample: "core" }, function (t) {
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

  S.scenario("H7 core: blocks, looks and marks, port 2 selected, its panel; context only per selection", { sample: "core", flags: ALL }, function (t) {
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
    t.equal(contexts(t), [], "no context on open: the host delivered it");
    t.tap(p5);
    t.equal(p5.getAttribute("aria-pressed"), "true", "port 5 selected");
    t.equal(p2.getAttribute("aria-pressed"), "false", "port 2 no longer selected");
    t.check(t.$$("button.port").every(function (b) { return b.tabIndex === 0; }), "every port is in the tab order");
    return t.until(function () { return contexts(t).length >= 1; }, "the context for port 5").then(function () {
      t.tap(t.port(2));
      return t.until(function () { return contexts(t).length >= 2; }, "the context for port 2");
    }).then(function () { return t.sleep(100); }).then(function () {
      t.equal(contexts(t), [
        "The user is looking at Core Switch (aa:00:00:00:00:03) in the device diagnostics view, port 5 (\"Printer\"; up; slow link).",
        "The user is looking at Core Switch (aa:00:00:00:00:03) in the device diagnostics view, port 2 (\"NAS\"; up; errors, flapping, half duplex, slow link).",
      ], "one context per selection");
    });
  });

  S.scenario("H8 big at 320 px: no sideways scroll, 52 ports, each one opens its panel", { sample: "big", width: 320 }, function (t) {
    return t.until(function () { return t.fromView("ui/notifications/size-changed").length > 0; }, "size-changed").then(function () {
      var root = t.doc().documentElement;
      t.check(root.scrollWidth <= root.clientWidth, "no sideways scroll (" + root.scrollWidth + " > " + root.clientWidth + ")");
      t.equal(t.$$("button.port").length, 52, "ports");
      t.check(t.$$("button.port").every(function (b) { return b.offsetWidth > 0 && b.offsetHeight > 0; }), "every port is drawn");
      t.check(t.$$(".chips .chip.issue").some(function (c) { return c.textContent === "overheating"; }), "overheating stays on the device's screen");
      // Each port, clicked, is the one selected and fills the panel: a disabled port or a lost handler shows here.
      var wrong = [];
      for (var i = 1; i <= 52; i++) {
        var port = t.port(i);
        if (!port || port.disabled) { wrong.push(i + " (missing or disabled)"); continue; }
        port.click();
        var pressed = t.$$("button.port").filter(function (b) { return b.getAttribute("aria-pressed") === "true"; });
        var title = t.text(".panel h2") || "";
        if (pressed.length !== 1 || pressed[0] !== t.port(i) || title.indexOf("Port " + i) !== 0 || /\d/.test(title.charAt(("Port " + i).length))) wrong.push(i + " (" + title + ")");
      }
      t.equal(wrong, [], "ports that did not select and show their panel");
    });
  });

  S.scenario("H8 flex: one row of five", { sample: "flex" }, function (t) {
    var blocks = t.$$(".face .block");
    t.equal(blocks.length, 1, "blocks");
    t.check(blocks[0].classList.contains("row"), "the block is one row");
    t.equal(blocks[0].querySelectorAll("button.port").length, 5, "ports");
    return Promise.resolve();
  });

  S.scenario("H8 gateway: header only, and no context", { sample: "gateway", flags: ALL }, function (t) {
    t.equal(t.text("h1"), "Gateway", "header");
    t.equal([t.$(".face"), t.$(".legend"), t.$(".panel")], [null, null, null], "no faceplate, legend or panel");
    return t.sleep(200).then(function () { t.equal(contexts(t), [], "context"); });
  });

  S.scenario("H9 hostile: names are text; the messages carry the MAC and the exact question", { sample: "hostile", flags: ALL }, function (t) {
    t.equal(dd(t, "Connected"), "<img src=x onerror=alert(1)>", "the client's name as literal text");
    t.equal(t.$$("img").length + t.$$("b").length, 0, "no markup from a name");
    t.tap(t.button("Trace its path"));
    t.tap(t.button("Ask Claude why"));
    return t.until(function () { return t.fromView("ui/message").length === 2; }, "two ui/message").then(function () {
      var sent = t.fromView("ui/message").map(function (m) { return m.params; });
      t.equal(sent[0], { role: "user", content: [{ type: "text", text: "Trace the network path of the client with MAC cc:00:00:00:00:09." }] }, "trace message");
      t.equal(sent[1].content[0].text, "Why is port 1 (\"a|b\") on Lab Switch (aa:00:00:00:00:07) flagged slow link? It is linked at 100 Mb full duplex, port maximum 1000 Mb, with 0 receive errors, 0 send errors, 0 drops and 0 link downs since the device restarted. What is the likely cause?", "why message");
      t.check(sent.every(function (m) { return !/img|onerror/.test(m.content[0].text); }), "no client name in a message");
      t.port(2).click();
      t.equal(dd(t, "Connected"), "\"; alert(1); //", "another hostile name as text");
    });
  });

  S.scenario("H9 a refused ui/message says so in the status line", { sample: "hostile", flags: caps({ nomessage: true }) }, function (t) {
    t.tap(t.button("Ask Claude why"));
    return t.until(function () { return !t.$("#status").hidden; }, "the status line").then(function () {
      t.equal(t.text("#status"), "Claude did not take the message.", "status");
      t.check(t.button("Ask Claude why"), "a refusal is not -32601: the button stays");
    });
  });

  S.scenario("H10 Refresh: one tools/call, locked for 10 s, the selected port kept, no context; hovering sends nothing", { sample: "core", flags: ALL }, function (t) {
    var before, call;
    t.tap(t.port(5));
    return t.until(function () { return contexts(t).length === 1; }, "the context for port 5").then(function () {
      // size-changed may land at any time as the frame settles; only messages a hover could cause count.
      before = t.fromView().filter(notSize).length;
      ["mouseover", "mouseenter", "mousemove"].forEach(function (type) { t.port(7).dispatchEvent(new MouseEvent(type, { bubbles: true })); });
      return t.sleep(200);
    }).then(function () {
      t.equal(t.fromView().filter(notSize).length, before, "hovering sends nothing");
      t.tap(t.$("#refresh"));
      t.check(t.$("#refresh").disabled, "Refresh is disabled at once");
      return t.until(function () { call = t.fromView("tools/call")[0]; return call && t.answerTo(call.id); }, "the refreshed device");
    }).then(function () { return t.sleep(150); }).then(function () {
      t.equal(call.params.arguments, { device: CORE }, "tools/call arguments");
      t.equal(t.port(5).getAttribute("aria-pressed"), "true", "port 5 still selected");
      t.equal(contexts(t).length, 1, "Refresh tells the model nothing");
      t.check(t.$("#refresh").disabled, "Refresh is still disabled after the answer");
      return t.sleep(9000); // real time: the tab must be in the foreground
    }).then(function () {
      t.check(t.$("#refresh").disabled, "Refresh is still disabled 9 s later");
      return t.until(function () { return !t.$("#refresh").disabled; }, "Refresh to come back", 3000);
    }).then(function () {
      t.equal(t.fromView("tools/call").length, 1, "tools/call count");
    });
  });

  S.scenario("H11 port 23: five names then +2 more, no trace; an unflagged port has no question and no note", { sample: "core", flags: ALL }, function (t) {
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

  // The first answer is held until the user has moved on and the second answer is drawn, then released: it must not
  // replace the screen. Removing the view's "if (token !== navigation) return;" guards makes this fail.
  S.scenario("a slow answer the user moved on from is dropped", { sample: "devices", flags: ALL }, function (t) {
    var core, desk;
    t.host.holdNextAnswer();
    t.tap(tileNamed(t, "Core Switch"));
    return t.until(function () { return t.host.held() === 1; }, "the Core Switch call, held").then(function () {
      core = t.fromView("tools/call")[0];
      t.tap(tileNamed(t, "Desk Switch"));
      return t.until(function () { return t.text("h1") === "Desk Switch"; }, "Desk Switch");
    }).then(function () {
      desk = t.fromView("tools/call")[1];
      t.equal(t.answerTo(core.id), null, "the Core Switch answer is still held while Desk Switch shows");
      t.host.release();
      return t.until(function () { return t.answerTo(core.id); }, "the held answer to go out");
    }).then(function () { return t.sleep(150); }).then(function () {
      t.equal([core.params.arguments.device, desk.params.arguments.device], [CORE, FLEX], "calls");
      t.equal(t.answerOrder([core.id, desk.id]), [desk.id, core.id], "answer order: Desk Switch first, then the stale Core Switch");
      t.check(t.answerTo(core.id).result, "the stale answer was a device result");
      t.equal(t.text("h1"), "Desk Switch", "the screen stays on the device the user moved to");
      t.check(t.$("#status").hidden, "no status line from the stale answer");
    });
  });

  /* --- P3a: H12-H18 ---------------------------------------------------------------------------------------------- */

  S.scenario("H12 tool-input only (a device): the skeleton, then the result replaces it and the frame grows once", { sample: "core", flags: caps({ inputonly: true }), start: skeletonUp }, function (t) {
    var app = t.$("#app"), sizesBefore;
    t.equal(app.getAttribute("aria-busy"), "true", "#app is busy");
    t.equal(t.$$(".skeleton .face .block").map(function (b) { return b.querySelectorAll(".sk-port").length; }), [12, 12], "24 grey ports in two blocks of 12");
    var rows = {};
    t.$$(".sk-port").forEach(function (p) { rows[p.getBoundingClientRect().top] = (rows[p.getBoundingClientRect().top] || 0) + 1; });
    t.equal(Object.keys(rows).map(function (k) { return rows[k]; }), [12, 12], "two rows of 12 at 760 px");
    t.equal(t.$$(".skeleton .bar .sk-title").length, 1, "a header bar");
    t.equal(t.$$(".sk-tile").length + t.$$(".tile").length + t.$$("button").length, 0, "no tiles and no buttons");
    t.equal(t.text(".skeleton .sr-only"), "Waiting for the answer…", "the words for a screen reader");
    t.check(t.$(".skeleton [aria-hidden=\"true\"] .sk-port"), "the shapes are hidden from a screen reader");
    var reduce = t.frame.contentWindow.matchMedia("(prefers-reduced-motion: no-preference)").matches;
    t.equal(getComputedStyle(t.$(".sk-port")).animationName, reduce ? "pulse" : "none", "the pulse follows prefers-reduced-motion");
    t.equal(t.$(".waiting"), null, "no still-waiting note yet");
    t.equal(t.fromView("tools/call").length + t.fromView("ui/update-model-context").length, 0, "nothing sent while waiting");
    return t.sleep(300).then(function () {
      var sizes = t.fromView("ui/notifications/size-changed");
      sizesBefore = sizes.length;
      t.check(sizesBefore > 0, "the skeleton reported its height");
      t.host.sendResult();
      return t.until(function () { return t.text("h1") === "Core Switch"; }, "the result");
    }).then(function () { return t.sleep(300); }).then(function () {
      t.equal(app.getAttribute("aria-busy"), null, "#app is no longer busy");
      t.equal(t.$(".skeleton"), null, "the skeleton is gone");
      var sizes = t.fromView("ui/notifications/size-changed").map(function (m) { return m.params.height; });
      var after = sizes.slice(sizesBefore);
      t.equal(after.length, 1, "one size-changed after the result (" + JSON.stringify(sizes) + ")");
      t.check(after[0] > sizes[sizesBefore - 1], "the frame grew (" + JSON.stringify(sizes) + ")");
    });
  });

  // With the 24 shapes in one block the skeleton is 463 px wide and the page scrolls sideways under about 488 px.
  S.scenario("H12 tool-input only at 320 px: the blocks wrap, no sideways scroll", { sample: "core", width: 320, flags: caps({ inputonly: true }), start: skeletonUp }, function (t) {
    var root = t.doc().documentElement;
    t.check(root.scrollWidth <= root.clientWidth, "no sideways scroll (" + root.scrollWidth + " > " + root.clientWidth + ")");
    var rows = {};
    t.$$(".sk-port").forEach(function (p) { rows[p.getBoundingClientRect().top] = (rows[p.getBoundingClientRect().top] || 0) + 1; });
    t.equal(Object.keys(rows).map(function (k) { return rows[k]; }), [6, 6, 6, 6], "four rows of 6");
    return Promise.resolve();
  });

  S.scenario("H12 tool-input only (no device): six grey tiles", { sample: "devices", flags: caps({ inputonly: true }), start: skeletonUp }, function (t) {
    t.equal(t.$$(".skeleton .tiles .sk-tile").length, 6, "six grey tiles");
    t.equal(t.$$(".sk-port").length, 0, "no grey ports");
    t.host.sendResult();
    return t.until(function () { return t.$$(".tile").length === 7; }, "the tiles").then(function () {
      t.equal(t.$$(".sk").length, 0, "no grey shapes left");
    });
  });

  S.scenario("H12 no result: \"Still waiting\" once the 60 s run out, gone with the result", { sample: "core", flags: caps({ inputonly: true }), clock: FAST, start: skeletonUp }, function (t) {
    var shown = Date.now();
    return t.until(function () { return t.$(".waiting"); }, "the still-waiting note", 3000).then(function () {
      t.check(Date.now() - shown >= 400, "the note waited about 60 s (scaled: " + (Date.now() - shown) + " ms)");
      t.equal(t.$$(".waiting").map(function (n) { return n.textContent; }), ["Still waiting for the answer."], "one note");
      t.equal(t.$(".waiting").getAttribute("role"), "status", "the note is read out");
      t.check(t.$(".skeleton"), "the skeleton stays");
      t.host.sendResult();
      return t.until(function () { return t.text("h1") === "Core Switch"; }, "the result");
    }).then(function () {
      t.equal(t.$(".waiting"), null, "the note is gone");
    });
  });

  S.scenario("H12 a result before 60 s: no note ever", { sample: "core", flags: caps({ inputonly: true }), clock: FAST, start: skeletonUp }, function (t) {
    t.host.sendResult();
    return t.until(function () { return t.text("h1") === "Core Switch"; }, "the result").then(function () {
      return t.sleep(1000);
    }).then(function () { t.equal(t.$(".waiting"), null, "no still-waiting note after the result"); });
  });

  var LONG = "<b>stopped</b> " + new Array(40).join("by the user ");
  S.scenario("H13 cancel during the skeleton: the sentence and the reason as text, cut to 200, no buttons", { sample: "core", flags: caps({ inputonly: true }), start: skeletonUp }, function (t) {
    t.host.cancel(LONG);
    return t.until(function () { return t.text(".sentence") === "The call was cancelled."; }, "the cancelled sentence").then(function () {
      t.equal(t.text("#app .muted"), LONG.slice(0, 200), "the reason, cut to 200 characters");
      t.equal(t.$$("#app [role=status] > p").map(function (n) { return n.textContent; }), ["The call was cancelled.", LONG.slice(0, 200)], "both are read out");
      t.equal(t.$$("#app b").length, 0, "the reason is text");
      t.equal(t.$$("button").length, 0, "no buttons");
      t.equal(t.$(".skeleton"), null, "no skeleton");
      t.equal(t.$("#app").getAttribute("aria-busy"), null, "not busy");
      t.host.sendResult(); // a result after the cancel draws afresh (a host should not send one)
      return t.until(function () { return t.text("h1") === "Core Switch"; }, "a later result");
    });
  });

  S.scenario("H13 cancel with no reason: the sentence alone", { sample: "devices", flags: caps({ inputonly: true }), start: skeletonUp }, function (t) {
    t.host.cancel();
    return t.until(function () { return t.text(".sentence") === "The call was cancelled."; }, "the cancelled sentence").then(function () {
      t.equal(t.$$("#app [role=status] > *").length, 1, "only the sentence");
      t.equal(t.$$("#app > *").length, 1, "nothing else on screen");
    });
  });

  // Removing the cancel handler's "navigation++" makes this fail: the held answer would draw Core Switch.
  S.scenario("H13 a drill-in answer that arrives after a cancel does not redraw", { sample: "devices", flags: ALL }, function (t) {
    var call;
    t.host.holdNextAnswer();
    t.tap(tileNamed(t, "Core Switch"));
    return t.until(function () { return t.host.held() === 1; }, "the Core Switch call, held").then(function () {
      call = t.fromView("tools/call")[0];
      t.host.cancel("The user stopped the call.");
      return t.until(function () { return t.text(".sentence") === "The call was cancelled."; }, "the cancelled sentence");
    }).then(function () {
      t.host.release();
      return t.until(function () { return t.answerTo(call.id); }, "the held answer to go out");
    }).then(function () { return t.sleep(200); }).then(function () {
      t.check(t.answerTo(call.id).result, "the late answer was a device result");
      t.equal(t.text(".sentence"), "The call was cancelled.", "the cancelled screen stays");
      t.equal(t.$("h1"), null, "no device drawn");
      t.equal(contexts(t), [], "nothing told to the model");
    });
  });

  // A late -32601 must not latch tools/call off: without the timeout's "pending.delete(id)" the second click sends
  // nothing.
  S.scenario("H14 a tools/call with no answer: the status says so after 60 s, the tile works again, late answers (-32601 too) are dropped", { sample: "devices", flags: ALL, clock: FAST }, function (t) {
    var core = tileNamed(t, "Core Switch"), call;
    t.host.holdNextAnswer();
    t.tap(core);
    t.check(core.disabled, "the tile is disabled while it waits");
    return t.until(function () { return t.text("#status") === TIMED_OUT; }, "the timeout sentence", 3000).then(function () {
      call = t.fromView("tools/call")[0];
      t.check(!core.disabled && core.isConnected, "the tile is clickable again");
      t.equal(t.$$(".tile").length, 7, "the tiles stay");
      t.host.send({ jsonrpc: "2.0", id: call.id, error: { code: -32601, message: "Method not found" } }); // a late refusal
      t.host.release(); // and the late answer
      return t.until(function () { return t.answerTo(call.id); }, "the late answer to go out");
    }).then(function () { return t.sleep(200); }).then(function () {
      t.equal(t.$(".cant"), null, "the late -32601 latched nothing off");
      t.equal(t.$("h1"), null, "the late answer did not replace the screen");
      t.equal(t.text("#status"), TIMED_OUT, "the status stays");
      t.tap(core);
      return t.until(function () { return t.text("h1") === "Core Switch"; }, "Core Switch, on a second click");
    }).then(function () {
      t.equal(t.fromView("tools/call").length, 2, "two calls");
    });
  });

  S.scenario("H14 ui/message with no answer: Claude may be waiting for the user, not a refusal", { sample: "hostile", flags: caps({ messagenever: true }), clock: FAST }, function (t) {
    t.tap(t.button("Ask Claude why"));
    return t.until(function () { return !t.$("#status").hidden; }, "the status line", 3000).then(function () {
      t.equal(t.text("#status"), "Claude didn't confirm the message; it may be waiting for you in the chat.", "status");
      t.check(t.button("Ask Claude why") && t.button("Trace its path"), "the buttons stay");
    });
  });

  // Without the bridge's -32601 latch this fails: the buttons would stay.
  S.scenario("H14 ui/message answered -32601 on a COMPAT host: the asking buttons go", { sample: "hostile", flags: caps({ message: false }), patch: compat("\"view-host|ui/message\": \"self-test only\"") }, function (t) {
    t.check(t.button("Ask Claude why") && t.button("Trace its path"), "both drawn for a COMPAT host");
    t.tap(t.button("Ask Claude why"));
    return t.until(function () { return !t.$("#status").hidden; }, "the status line").then(function () {
      t.equal(t.answerTo(t.fromView("ui/message")[0].id).error.code, -32601, "the host answered -32601");
      t.equal(t.text("#status"), "Claude did not take the message.", "status");
      t.equal([t.button("Ask Claude why"), t.button("Trace its path")], [null, null], "the buttons are gone");
      t.port(2).click();
      t.port(1).click();
      t.equal(t.button("Ask Claude why"), null, "and stay gone");
    });
  });

  S.scenario("H15 ping, an unknown request and teardown are answered; an unknown notification is ignored", { sample: "devices", flags: ALL }, function (t) {
    var ping = t.host.request("ping"), bogus = t.host.request("ui/bogus", { x: 1 });
    t.host.send({ jsonrpc: "2.0", method: "ui/notifications/bogus", params: {} });
    var teardown;
    return t.until(function () { return t.replyTo(ping) && t.replyTo(bogus); }, "two answers").then(function () { return t.sleep(200); }).then(function () {
      t.equal(t.replyTo(ping), { jsonrpc: "2.0", id: ping, result: {} }, "ping");
      t.equal(t.replyTo(bogus), { jsonrpc: "2.0", id: bogus, error: { code: -32601, message: "Method not found" } }, "ui/bogus");
      t.equal(replies(t), [t.replyTo(ping), t.replyTo(bogus)], "every reply the view sent: none to the notification");
      teardown = t.host.request("ui/resource-teardown", {});
      return t.until(function () { return t.replyTo(teardown); }, "the teardown answer");
    }).then(function () { return t.sleep(200); }).then(function () {
      t.equal(t.replyTo(teardown), { jsonrpc: "2.0", id: teardown, result: {} }, "teardown");
      t.equal(replies(t).length, 3, "and one more reply, to teardown");
      t.equal(t.$$(".tile").length, 7, "the screen is untouched");
    });
  });

  // Removing the teardown handler's "navigation++" makes this fail: the held answer would draw Core Switch.
  S.scenario("H15 teardown drops an answer still on its way", { sample: "devices", flags: ALL }, function (t) {
    var call, teardown;
    t.host.holdNextAnswer();
    t.tap(tileNamed(t, "Core Switch"));
    return t.until(function () { return t.host.held() === 1; }, "the Core Switch call, held").then(function () {
      call = t.fromView("tools/call")[0];
      teardown = t.host.request("ui/resource-teardown", { reason: "closed" });
      return t.until(function () { return t.replyTo(teardown); }, "the teardown answer");
    }).then(function () {
      t.host.release();
      return t.until(function () { return t.answerTo(call.id); }, "the held answer to go out");
    }).then(function () { return t.sleep(200); }).then(function () {
      t.equal(t.$("h1"), null, "the answer after teardown did not draw");
      t.equal(contexts(t), [], "nothing told to the model");
    });
  });

  function failedHandshake(t) {
    t.equal(t.text("#app"), FAILED, "the failed sentence");
    t.equal(t.$("#app .sentence").getAttribute("role"), "status", "the sentence is read out");
    t.equal(t.$("#app").getAttribute("aria-busy"), null, "not busy");
    return t.sleep(400).then(function () {
      t.equal(t.fromView().map(function (m) { return m.method; }), ["ui/initialize"], "nothing after ui/initialize");
      var ping = t.host.request("ping");
      return t.sleep(200).then(function () { t.equal(t.replyTo(ping), null, "a failed view answers nothing, not even ping"); });
    });
  }
  S.scenario("H15b handshake refused: the failed sentence, nothing more", { sample: "devices", flags: caps({ initrefuse: true }), start: function (t) { return t.text("#app") === FAILED; } }, failedHandshake);
  S.scenario("H15b handshake never answered: the failed sentence after 15 s, nothing more", { sample: "devices", flags: caps({ initnever: true }), clock: FAST, start: function (t) { return t.text("#app") === FAILED; } }, failedHandshake);
  S.scenario("H15b handshake answered with a result that is no object: the failed sentence, nothing more", { sample: "devices", flags: caps({ initbad: true }), start: function (t) { return t.text("#app") === FAILED; } }, failedHandshake);

  // Without the Map (a "1" finding the numeric 1) or the answer's shape check, one of these completes the handshake.
  S.scenario("H15b answers that are not answers do not complete the handshake", { sample: "devices", flags: caps({ inithold: true }), start: initSent }, function (t) {
    var id = t.fromView("ui/initialize")[0].id;
    t.host.send({ jsonrpc: "2.0", id: String(id), result: VALID_INIT }); // the id as a string
    t.host.send({ jsonrpc: "2.0", id: id }); // neither a result nor an error
    t.host.send({ jsonrpc: "2.0", id: id, result: VALID_INIT, error: { code: -32000, message: "both" } }); // both
    t.host.send({ jsonrpc: "2.0", id: id, error: { code: "-32000", message: "a code that is no integer" } });
    t.host.send({ jsonrpc: "2.0", id: id, error: { code: -32000 } }); // no message
    return t.sleep(300).then(function () {
      t.equal(t.fromView().map(function (m) { return m.method; }), ["ui/initialize"], "no initialized notification");
      t.equal(t.text("#app"), WAITING, "still waiting");
      t.check(t.host.releaseInit(), "the real answer was held");
      return t.until(function () { return t.$$(".tile").length === 7; }, "the tiles, after the real answer");
    }).then(function () {
      t.equal(t.fromView("ui/notifications/initialized").length, 1, "initialized once");
      t.equal(t.$$("button.tile").length, 7, "the tiles are buttons");
    });
  });

  // Only a well-formed -32601 latches a method off, and only the exact id settles a call. Without the Map the string id
  // draws Desk Switch; without the error's shape check the bare -32601 latches tools/call off.
  S.scenario("H15b a malformed or mis-addressed answer neither settles a tools/call nor latches it off", { sample: "devices", flags: ALL }, function (t) {
    var call;
    t.host.holdNextAnswer();
    t.tap(tileNamed(t, "Core Switch"));
    return t.until(function () { return t.host.held() === 1; }, "the Core Switch call, held").then(function () {
      call = t.fromView("tools/call")[0];
      t.host.send({ jsonrpc: "2.0", id: String(call.id), result: { _meta: { "unifi-network/view": t.sample.results.flex } } }); // the id as a string
      t.host.send({ jsonrpc: "2.0", id: call.id, error: { code: -32601 } }); // no message
      t.host.send({ jsonrpc: "2.0", id: call.id, error: { code: -32601.5, message: "Method not found" } });
      return t.sleep(300);
    }).then(function () {
      t.equal(t.$("h1"), null, "nothing drawn");
      t.equal(t.$(".cant"), null, "tools/call not latched off");
      t.check(tileNamed(t, "Core Switch").disabled, "the call still waits");
      t.host.release();
      return t.until(function () { return t.text("h1") === "Core Switch"; }, "the real answer");
    }).then(function () {
      t.tap(t.button("Back"));
      t.tap(tileNamed(t, "Desk Switch"));
      return t.until(function () { return t.text("h1") === "Desk Switch"; }, "a second call");
    });
  });

  // Without the "connecting" phase's filter the ping is answered and the early result draws, with no capability known.
  S.scenario("H15b before the handshake is done only its answer counts: no ping answered, no notification taken", { sample: "devices", flags: caps({ inithold: true }), start: initSent }, function (t) {
    var ping = t.host.request("ping");
    t.host.send({ jsonrpc: "2.0", method: "ui/notifications/tool-input", params: { arguments: {} } });
    t.host.sendResult("core");
    t.host.cancel("too early");
    return t.sleep(300).then(function () {
      t.equal(t.replyTo(ping), null, "no answer to ping");
      t.equal(t.text("#app"), WAITING, "nothing drawn");
      t.equal(t.$("#app").getAttribute("aria-busy"), "true", "still busy");
      t.host.releaseInit();
      return t.until(function () { return t.$$(".tile").length === 7; }, "the tiles, after the handshake");
    }).then(function () {
      t.equal(t.$$("button.tile").length, 7, "drawn with the capabilities known");
      var later = t.host.request("ping");
      return t.until(function () { return t.replyTo(later); }, "a ping after the handshake");
    });
  });

  // Without the id check an id:null cancel draws the cancelled screen; without the params check teardown closes.
  S.scenario("H15 malformed requests: -32600 for a missing-type id, -32602 for bad params; malformed notifications are ignored", { sample: "devices", flags: ALL }, function (t) {
    var send = function (m) { m.jsonrpc = "2.0"; t.host.send(m); };
    send({ id: null, method: "ui/notifications/tool-cancelled", params: { reason: "x" } });
    send({ id: { a: 1 }, method: "ping" });
    send({ id: 1.5, method: "ping" });
    send({ id: "h-1", method: 7 });
    send({ id: "h-2", method: "ping", params: "x" });
    send({ id: "h-3", method: "ui/resource-teardown", params: [1] });
    send({ method: "ui/notifications/tool-cancelled", params: "x" });
    send({ method: "ui/notifications/tool-cancelled", params: { reason: 5 } });
    send({ method: "ui/notifications/tool-result", params: [1] });
    send({ id: "h-4", method: "ping" });
    var invalid = { code: -32600, message: "Invalid Request" };
    return t.until(function () { return t.replyTo("h-4"); }, "the last ping's answer").then(function () { return t.sleep(150); }).then(function () {
      t.equal(replies(t).map(function (m) { return [m.id, m.error || m.result]; }), [
        [null, invalid], [null, invalid], [null, invalid], ["h-1", invalid],
        ["h-2", { code: -32602, message: "Invalid params" }], ["h-3", { code: -32602, message: "Invalid params" }], ["h-4", {}],
      ], "the replies, in order");
      t.equal(t.$$(".tile").length, 7, "the screen is untouched");
      t.equal(t.$(".sentence"), null, "no cancelled screen");
    });
  });

  // Teardown closes the bridge. Without it the result after teardown draws Core Switch, the tile sends a tools/call,
  // the ping is answered or the resize is reported.
  S.scenario("H15 after teardown nothing comes in or goes out: results, cancels, clicks, pings and resizes", { sample: "devices", flags: ALL }, function (t) {
    var teardown = t.host.request("ui/resource-teardown", {}), sizes;
    return t.until(function () { return t.replyTo(teardown); }, "the teardown answer").then(function () {
      sizes = t.fromView("ui/notifications/size-changed").length;
      t.host.sendResult("core");
      t.host.cancel("after teardown");
      t.tap(tileNamed(t, "Core Switch"));
      t.frame.style.width = "320px"; // the tiles reflow into one column: a taller page
      return t.sleep(400);
    }).then(function () {
      var ping = t.host.request("ping");
      return t.sleep(200).then(function () { t.equal(t.replyTo(ping), null, "no answer to ping"); });
    }).then(function () {
      t.equal(t.$("h1"), null, "no result drawn");
      t.equal(t.$(".sentence"), null, "no cancelled screen");
      t.equal(t.fromView("tools/call").length, 0, "no tools/call");
      t.equal(t.fromView("ui/notifications/size-changed").length, sizes, "no size-changed");
    });
  });

  // Without the page's settled() in its teardown handler the note appears after teardown.
  S.scenario("H15 teardown during the skeleton: no still-waiting note after it", { sample: "core", flags: caps({ inputonly: true }), clock: FAST, start: skeletonUp }, function (t) {
    var teardown = t.host.request("ui/resource-teardown", {});
    return t.until(function () { return t.replyTo(teardown); }, "the teardown answer").then(function () { return t.sleep(1000); }).then(function () {
      t.equal(t.$(".waiting"), null, "no note");
      t.equal(t.$("#app").getAttribute("aria-busy"), null, "not busy");
    });
  });

  // A handler before the page's throws: the page's still runs (not busy, no note), and the answer says it failed.
  // Running the handlers in one try (the first throw skipping the rest) makes this fail.
  S.scenario("H15 a teardown handler that throws: the others still run, and the answer is an internal error", { sample: "core", flags: caps({ inputonly: true }), clock: FAST, start: skeletonUp, patch: [
    ["  app.onTeardown(function () {\n", "  app.onTeardown(function () { throw new Error(\"cleanup failed\"); });\n  app.onTeardown(function () {\n"],
  ] }, function (t) {
    var teardown = t.host.request("ui/resource-teardown", {});
    return t.until(function () { return t.replyTo(teardown); }, "the teardown answer").then(function () { return t.sleep(1000); }).then(function () {
      t.equal(t.replyTo(teardown).error, { code: -32603, message: "Internal error" }, "the answer");
      t.equal(t.$("#app").getAttribute("aria-busy"), null, "the page's handler ran: not busy");
      t.equal(t.$(".waiting"), null, "and no note");
    });
  });

  S.scenario("H15c serverTools off: no tools/call at all; the tiles say why", { sample: "devices", flags: caps({ serverTools: false }) }, function (t) {
    t.equal(t.text(".cant"), CANT, "the sentence");
    t.equal(t.$$(".tile").length, 7, "the tiles show");
    t.equal(t.$$("button.tile").length, 0, "none of them is a button");
    t.tap(tileNamed(t, "Core Switch"));
    return t.sleep(300).then(function () {
      t.equal(t.fromView("tools/call").length, 0, "no tools/call");
      t.equal(t.$("h1"), null, "nothing opened");
    });
  });

  S.scenario("H15c serverTools off: a device has no Refresh, the sentence in its place; ports still work", { sample: "core", flags: caps({ serverTools: false }) }, function (t) {
    t.equal(t.$("#refresh"), null, "no Refresh");
    t.equal(t.text(".bar .cant"), CANT, "the sentence where Refresh was");
    t.tap(t.port(5));
    return t.until(function () { return contexts(t).length === 1; }, "the port's context").then(function () {
      t.equal(t.port(5).getAttribute("aria-pressed"), "true", "port 5 selected");
      t.equal(t.fromView("tools/call").length, 0, "no tools/call");
    });
  });

  S.scenario("H15c candidates with serverTools off: cards and the sentence", { sample: "message", flags: caps({ serverTools: false }) }, function (t) {
    t.equal(t.text(".cant"), CANT, "the sentence");
    t.equal(t.$$("button.tile").length, 0, "no candidate is a button");
    return Promise.resolve();
  });

  // Without the bridge's -32601 latch this fails: the second click sends a second tools/call.
  S.scenario("H15d serverTools off on a COMPAT host: one call, -32601, then the sentence and no second call", { sample: "devices", flags: caps({ serverTools: false }), patch: compat("\"view-host|tools/call\": \"self-test only\"") }, function (t) {
    t.equal(t.$(".cant"), null, "no sentence while the call is allowed");
    t.equal(t.$$("button.tile").length, 7, "the tiles are buttons");
    t.tap(tileNamed(t, "Core Switch"));
    return t.until(function () { return t.$(".cant"); }, "the sentence after -32601").then(function () {
      var call = t.fromView("tools/call")[0];
      t.equal(t.answerTo(call.id).error.code, -32601, "the host answered -32601");
      t.equal(t.text(".cant"), CANT, "the sentence");
      t.equal(t.$$("button.tile").length, 0, "the tiles are cards now");
      t.tap(tileNamed(t, "Desk Switch"));
      return t.sleep(300);
    }).then(function () {
      t.equal(t.fromView("tools/call").length, 1, "no second tools/call");
    });
  });

  S.scenario("H15d a COMPAT entry for another host does not apply", { sample: "devices", flags: caps({ serverTools: false }), patch: compat("\"another-host|tools/call\": \"self-test only\"") }, function (t) {
    t.equal(t.text(".cant"), CANT, "strict: the sentence from the start");
    t.equal(t.$$("button.tile").length, 0, "no tile is a button");
    return Promise.resolve();
  });

  function noAsking(t) {
    t.equal(t.button("Ask Claude why"), null, "no Ask Claude why on flagged port 1");
    t.equal(t.button("Trace its path"), null, "no Trace its path for port 1's one client");
    t.tap(t.port(2));
    t.tap(t.port(1));
    return t.sleep(300).then(function () {
      t.equal(t.button("Ask Claude why"), null, "still none after clicks");
      t.equal(t.fromView("ui/message").length, 0, "no ui/message");
    });
  }
  S.scenario("H15e message absent: no Ask Claude, no Trace, no ui/message", { sample: "hostile", flags: caps({ message: false }) }, noAsking);
  S.scenario("H15e message without text: no Ask Claude, no Trace, no ui/message", { sample: "hostile", flags: caps({ message: false, messagenotext: true }) }, function (t) {
    t.equal(t.answerTo(t.fromView("ui/initialize")[0].id).result.hostCapabilities.message, {}, "message is declared, without text");
    return noAsking(t);
  });
  S.scenario("H15e updateModelContext absent: a port click sends no context, and nothing errors", { sample: "core", flags: caps({ updateModelContext: false }) }, function (t) {
    t.tap(t.port(5));
    return t.sleep(300).then(function () {
      t.equal(t.port(5).getAttribute("aria-pressed"), "true", "port 5 selected");
      t.equal(t.fromView("ui/update-model-context").length, 0, "no ui/update-model-context");
      t.check(t.$("#status").hidden, "no status line");
    });
  });

  // Without the page's "if (announce)" this fails at the end: after the user's clicks (so the bridge's backstop no
  // longer holds anything back), a portless result from the host would announce Hall AP.
  S.scenario("H18 portless: no context on load, nor from a host result after clicks; one per tile click and per Back", { sample: "portless", flags: ALL }, function (t) {
    t.equal(t.text("h1"), "Hall AP", "the portless device");
    return t.sleep(300).then(function () {
      t.equal(contexts(t), [], "no context on load");
      t.host.sendResult("devices");
      return t.until(function () { return t.$$(".tile").length === 7; }, "the tiles");
    }).then(function () {
      t.tap(tileNamed(t, "Gateway"));
      return t.until(function () { return contexts(t).length === 1; }, "the Gateway context");
    }).then(function () {
      t.tap(t.button("Back"));
      return t.until(function () { return contexts(t).length === 2; }, "the Back context");
    }).then(function () { return t.sleep(200); }).then(function () {
      t.equal(contexts(t), [
        "The user is looking at Gateway (aa:00:00:00:00:04) in the device diagnostics view.",
        "The user is looking at the device list in the device diagnostics view.",
      ], "exactly one per click");
      t.host.sendResult("portless");
      return t.until(function () { return t.text("h1") === "Hall AP"; }, "Hall AP again, from the host");
    }).then(function () { return t.sleep(300); }).then(function () {
      t.equal(contexts(t).length, 2, "a portless result from the host after clicks tells the model nothing");
    });
  });

  // Without the page's select(chosen, announce) (select(chosen, true)) this fails: a host's result would announce port 2.
  S.scenario("H18 core: no context on load, nor from a second host result after a click; one per port click", { sample: "core", flags: ALL }, function (t) {
    return t.sleep(300).then(function () {
      t.equal(contexts(t), [], "no context on load");
      t.tap(t.port(5));
      return t.until(function () { return contexts(t).length === 1; }, "the port 5 context");
    }).then(function () {
      t.host.sendResult("core");
      return t.sleep(300);
    }).then(function () {
      t.equal(t.port(2).getAttribute("aria-pressed"), "true", "the new result drew afresh (port 2 chosen)");
      t.equal(contexts(t).length, 1, "a host result after a click tells the model nothing");
      t.host.sendResult("portless");
      return t.until(function () { return t.text("h1") === "Hall AP"; }, "Hall AP");
    }).then(function () { return t.sleep(300); }).then(function () {
      t.equal(contexts(t).length, 1, "nor does a portless one");
      t.host.sendResult("devices");
      return t.until(function () { return t.$$(".tile").length === 7; }, "the tiles");
    }).then(function () {
      t.tap(tileNamed(t, "Core Switch"));
      return t.until(function () { return contexts(t).length === 2; }, "the tile's context");
    }).then(function () {
      t.tap(t.port(11));
      return t.until(function () { return contexts(t).length === 3; }, "the port's context");
    }).then(function () { return t.sleep(200); }).then(function () {
      var c = contexts(t);
      t.check(/port 2 \("NAS"/.test(c[1]), "the tile click announced the chosen port (" + c[1] + ")");
      t.check(/port 11 \("Old hub"; up\)\.$/.test(c[2]), "the port click announced port 11 (" + c[2] + ")");
      t.equal(c.length, 3, "exactly one per click");
    });
  });

  // The page's rule taken out (patched to announce on every render): the bridge's latch still holds context back until
  // the user presses or types. Removing the latch ("toModel && !acted") makes this fail.
  S.scenario("H18 backstop: with the page's rule taken out, nothing reaches the model before a gesture", { sample: "core", flags: ALL, patch: [
    ["    select(chosen, announce);\n", "    select(chosen, true);\n"],
    ["      if (announce) tellModel(device, null);\n", "      tellModel(device, null);\n"],
  ] }, function (t) {
    return t.sleep(300).then(function () {
      t.equal(contexts(t), [], "no context on load, though the patched page asked");
      t.host.sendResult("portless");
      return t.until(function () { return t.text("h1") === "Hall AP"; }, "Hall AP");
    }).then(function () { return t.sleep(300); }).then(function () {
      t.equal(contexts(t), [], "nor from a portless result");
      t.host.sendResult("core");
      return t.until(function () { return t.text("h1") === "Core Switch"; }, "Core Switch");
    }).then(function () {
      t.key(t.port(5)); // a key press counts as the user's action
      return t.until(function () { return contexts(t).length === 1; }, "the context after a key press");
    }).then(function () {
      t.check(/port 5 \("Printer"/.test(contexts(t)[0]), "the key press's port");
    });
  });

  /* --- P3a review findings ---------------------------------------------------------------------------------------- */

  // Without the redraw from the current selection the panel shows port 2's buttons beside port 5 selected; without
  // the selection check the status line speaks of port 2's question.
  S.scenario("a -32601 to ui/message after the user picked another port redraws that port's panel, and says nothing of the old question", { sample: "core", flags: caps({ messagenever: true }) }, function (t) {
    var asked;
    t.tap(t.button("Ask Claude why")); // port 2, selected on load
    return t.until(function () { return t.fromView("ui/message").length === 1; }, "the question").then(function () {
      asked = t.fromView("ui/message")[0];
      t.tap(t.port(5));
      t.equal(t.text(".panel h2"), "Port 5 · Printer", "port 5's panel");
      t.check(t.button("Ask Claude why"), "port 5 is flagged: it has the button");
      t.host.send({ jsonrpc: "2.0", id: asked.id, error: { code: -32601, message: "Method not found" } });
      return t.until(function () { return !t.button("Ask Claude why"); }, "the asking buttons to go");
    }).then(function () { return t.sleep(100); }).then(function () {
      t.equal(t.port(5).getAttribute("aria-pressed"), "true", "port 5 still selected");
      t.equal(t.text(".panel h2"), "Port 5 · Printer", "the panel is still port 5's");
      t.check(t.$("#status").hidden, "no status about port 2's question");
      t.tap(t.port(2));
      t.equal(t.button("Ask Claude why"), null, "port 2 has no button either now");
    });
  });

  // Without the navigation check the timeout's sentence lands on the device list.
  S.scenario("a ui/message timeout after Back says nothing on the list", { sample: "devices", flags: caps({ messagenever: true }), clock: FAST }, function (t) {
    t.tap(tileNamed(t, "Core Switch"));
    return t.until(function () { return t.text("h1") === "Core Switch"; }, "Core Switch").then(function () {
      t.tap(t.button("Ask Claude why"));
      t.tap(t.button("Back"));
      return t.until(function () { return t.$$(".tile").length === 7; }, "the tiles");
    }).then(function () { return t.sleep(1200); }).then(function () {
      t.equal(t.fromView("ui/message").length, 1, "the question went out");
      t.check(t.$("#status").hidden, "no status on the list (" + t.text("#status") + ")");
    });
  });

  // Reading any non-null marker as declared makes this fail: the tiles would be buttons and the asking buttons drawn.
  S.scenario("capability markers declared false are read as absent", { sample: "devices", flags: { falsecaps: true } }, function (t) {
    t.equal(t.answerTo(t.fromView("ui/initialize")[0].id).result.hostCapabilities, { serverTools: false, message: { text: false }, updateModelContext: { text: false } }, "what the host declared");
    t.equal(t.text(".cant"), CANT, "the can't-fetch sentence");
    t.equal(t.$$("button.tile").length, 0, "no tile is a button");
    t.host.sendResult("hostile");
    return t.until(function () { return t.text("h1") === "Lab Switch"; }, "Lab Switch").then(function () {
      t.equal([t.button("Ask Claude why"), t.button("Trace its path"), t.$("#refresh")], [null, null, null], "no asking buttons, no Refresh");
      t.tap(t.port(2));
      return t.sleep(300);
    }).then(function () {
      t.equal(t.fromView("ui/update-model-context").length + t.fromView("ui/message").length + t.fromView("tools/call").length, 0, "nothing sent");
    });
  });

  // The bridge as served: a script's press, key or click is not the user's. Without "if (event.isTrusted)" this fails.
  S.scenario("synthetic input does not count as the user's: no message, no context", { sample: "hostile", flags: ALL, trusted: true }, function (t) {
    t.tap(t.button("Ask Claude why"));
    t.key(t.button("Trace its path"));
    t.activate(t.button("Ask Claude why"));
    return t.sleep(100).then(function () {
      t.equal(t.text("#status"), NOTHING_SENT, "the status says nothing was sent, not that Claude refused");
      t.tap(t.port(2));
      t.key(t.port(1));
      t.activate(t.port(2));
      return t.sleep(300);
    }).then(function () {
      t.equal(t.fromView("ui/message").length + t.fromView("ui/update-model-context").length, 0, "nothing reached the model");
    });
  });

  // An assistive technology's default action, or voice control, fires a click with no press or key before it. Without
  // "click" among the bridge's GESTURES this fails.
  S.scenario("a click with no press or key before it counts as the user's", { sample: "hostile", flags: ALL }, function (t) {
    t.activate(t.button("Ask Claude why"));
    return t.until(function () { return t.fromView("ui/message").length === 1; }, "the question").then(function () {
      t.activate(t.port(2));
      return t.until(function () { return contexts(t).length === 1; }, "the port's context");
    }).then(function () {
      t.check(/port 2 /.test(contexts(t)[0]), "port 2's context (" + contexts(t)[0] + ")");
      t.check(t.$("#status").hidden, "no status");
    });
  });

  // D9: a device MAC that is no MAC never reaches the model. Without the page's isMac checks the context and the
  // question carry it, and Refresh and the tile are drawn.
  S.scenario("a device whose MAC is no MAC: no question, no Refresh, and the context leaves it out", { sample: "hostileMac", flags: ALL }, function (t) {
    t.equal(t.text("h1"), "Odd Switch", "the device");
    t.equal(t.$("#refresh"), null, "no Refresh");
    t.equal(t.button("Ask Claude why"), null, "no question on flagged port 1");
    t.check(t.button("Trace its path"), "the trace names only the client's valid MAC: drawn");
    t.tap(t.button("Trace its path"));
    t.tap(t.port(2));
    return t.until(function () { return t.fromView("ui/message").length === 1 && contexts(t).length === 1; }, "the trace and the context").then(function () {
      t.equal(contexts(t), ["The user is looking at Odd Switch in the device diagnostics view, port 2 (\"Port 2\"; up)."], "the context, without the MAC");
      t.equal(t.fromView("ui/message")[0].params.content[0].text, "Trace the network path of the client with MAC cc:00:00:00:00:0b.", "the trace");
      var out = JSON.stringify(t.fromView().filter(notSize));
      t.check(out.indexOf("Ignore") < 0 && out.indexOf("aa:bb") < 0, "the bad MAC went nowhere");
    });
  });

  S.scenario("a tile whose MAC is no MAC is a card, not a button", { sample: "hostileMacs", flags: ALL }, function (t) {
    t.equal(t.$$(".tile").length, 2, "two tiles");
    t.equal(tileNamed(t, "Gateway").tagName, "BUTTON", "Gateway opens");
    t.equal(tileNamed(t, "Odd Switch").tagName, "DIV", "Odd Switch does not");
    t.equal(t.$(".cant"), null, "no can't-fetch sentence: the host is not the reason");
    t.tap(tileNamed(t, "Odd Switch"));
    return t.sleep(300).then(function () {
      t.equal(t.fromView("tools/call").length, 0, "no tools/call");
    });
  });

  // Without Back's "navigation++" the held Refresh answer draws Core Switch over the list.
  S.scenario("Back drops a Refresh answer still on its way", { sample: "devices", flags: ALL }, function (t) {
    var refresh;
    t.tap(tileNamed(t, "Core Switch"));
    return t.until(function () { return t.text("h1") === "Core Switch"; }, "Core Switch").then(function () {
      t.host.holdNextAnswer();
      t.tap(t.$("#refresh"));
      return t.until(function () { return t.host.held() === 1; }, "the Refresh call, held");
    }).then(function () {
      refresh = t.fromView("tools/call")[1];
      t.tap(t.button("Back"));
      t.equal(t.$$(".tile").length, 7, "the list");
      t.host.release();
      return t.until(function () { return t.answerTo(refresh.id); }, "the held answer to go out");
    }).then(function () { return t.sleep(200); }).then(function () {
      t.check(t.answerTo(refresh.id).result, "the late answer was a device result");
      t.equal(t.$("h1"), null, "the list stays");
      t.equal(t.$$(".tile").length, 7, "seven tiles");
    });
  });

  // The 10 s lock is for a kept console answer; a call with none comes back at once. Clock 0.02: the 60 s timeout is
  // 1.2 s and the lock would be 0.2 s, so "at once" is checked within the next 20 ms poll.
  S.scenario("Refresh comes back at once after a call that got no answer", { sample: "core", flags: caps({ toolsnever: true }), clock: 0.02 }, function (t) {
    t.tap(t.$("#refresh"));
    t.check(t.$("#refresh").disabled, "disabled while it waits");
    return t.until(function () { return t.text("#status") === TIMED_OUT; }, "the timeout sentence", 4000).then(function () {
      t.check(!t.$("#refresh").disabled, "Refresh is back with the sentence");
      t.tap(t.$("#refresh"));
      return t.until(function () { return t.fromView("tools/call").length === 2; }, "a second Refresh to go out");
    });
  });

  // The Protocol reference caps a ui/message at 8,000 characters. Without the bridge's MESSAGE_LIMIT this question
  // (patched to run long) goes out.
  S.scenario("a ui/message over 8,000 characters is not sent", { sample: "hostile", flags: ALL, patch: [
    [" link downs since the device restarted. What is the likely cause?\";", " link downs since the device restarted. What is the likely cause?\" + new Array(8000).join(\"x\");"],
  ] }, function (t) {
    t.tap(t.button("Ask Claude why"));
    return t.sleep(300).then(function () {
      t.equal(t.fromView("ui/message").length, 0, "no ui/message");
      t.equal(t.text("#status"), NOTHING_SENT, "status");
      t.tap(t.button("Trace its path"));
      return t.until(function () { return t.fromView("ui/message").length === 1; }, "a short message still goes");
    });
  });

  /* --- real input (?input=real): the bridge as served, each gesture path on its own ---------------------------- */

  function onlyGesture(type) { return [["var GESTURES = [\"pointerdown\", \"keydown\", \"click\"];", "var GESTURES = [\"" + type + "\"];"]]; }
  function realQuestion(t, path) {
    t.tap(t.button("Ask Claude why")); // scripted first: refused
    return t.sleep(300).then(function () {
      t.equal(t.fromView("ui/message").length, 0, "a scripted click sends nothing");
      t.prompt("click the \"Ask Claude why\" button in the frame (" + path + ")");
      return t.until(function () { return t.fromView("ui/message").length === 1; }, "a real click", 180000);
    }).then(function () {
      t.prompt(null);
      t.check(/^Why is port 1 /.test(t.fromView("ui/message")[0].params.content[0].text), "the question went out");
    });
  }
  S.real("real input: a press (pointerdown alone) opens the latch", { sample: "hostile", flags: ALL, patch: onlyGesture("pointerdown") },
    "click \"Ask Claude why\" in the frame", function (t) { return realQuestion(t, "pointerdown"); });
  S.real("real input: a click (click alone) opens the latch", { sample: "hostile", flags: ALL, patch: onlyGesture("click") },
    "click \"Ask Claude why\" in the frame", function (t) { return realQuestion(t, "click"); });
  S.real("real input: a key (keydown alone) opens the latch", { sample: "core", flags: ALL, patch: onlyGesture("keydown") },
    "press Enter while port 11 has focus", function (t) {
      t.key(t.port(5)); // scripted first: selects port 5, tells the model nothing
      return t.sleep(300).then(function () {
        t.equal(contexts(t), [], "a scripted key press tells the model nothing");
        t.port(11).focus();
        t.check(t.doc().activeElement === t.port(11), "port 11 has focus");
        t.prompt("press Enter (port 11 has focus)");
        return t.until(function () { return contexts(t).length === 1; }, "a real key press", 180000);
      }).then(function () {
        t.prompt(null);
        t.check(/port 11 \("Old hub"; up\)\.$/.test(contexts(t)[0]), "port 11's context (" + contexts(t)[0] + ")");
      });
    });

  S.byHand("H6 the theme blend and colours look right in each theme", "needs eyes: open the host page and switch the theme");
  S.byHand("H7 Tab reaches every port; Enter and Space select", "needs a real keyboard: synthetic key events do not activate buttons");
  S.byHand("H7 the port 2 panel matches the spec's sketch", "needs eyes");
  S.byHand("H8 blocks wrap cleanly at 320 px", "needs eyes (the scripted check covers scroll width, that every port is drawn and that each one opens its panel)");
  S.byHand("H12 the skeleton looks like what replaces it, and pulses only without reduced motion", "needs eyes: tick 'send tool-input, hold the result', reload, then 'Send the result'");
})(window.SelfTest);

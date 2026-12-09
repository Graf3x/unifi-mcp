/* Self-test scenarios for the device diagnostics view (the faceplate plan's H1-H11, where they can be scripted), loaded
   by selftest.js for ?selftest=1&view=device-diagnostics. */
(function (S) {
  "use strict";
  var CORE = "aa:00:00:00:00:03", RACK = "aa:00:00:00:00:05", FLEX = "aa:00:00:00:00:06";
  var GROUNDS = { dark: "rgb(15, 19, 24)", light: "rgb(246, 248, 250)" };
  function tileNamed(t, name) { return t.$$(".tile").filter(function (b) { var n = b.querySelector(".name"); return n && n.textContent === name; })[0] || null; }
  function dd(t, term) {
    var dts = t.$$(".facts dt");
    for (var i = 0; i < dts.length; i++) if (dts[i].textContent === term) return dts[i].nextElementSibling.textContent;
    return null;
  }

  S.scenario("H1 devices: tiles in the server's order, marks; handshake order; the frame grows", { sample: "devices" }, function (t) {
    // The first report can come before the result is drawn; wait for the one that measures the tiles.
    var grown = function () { var s = t.fromView("ui/notifications/size-changed"); return s.length > 0 && s[s.length - 1].params.height > 80; };
    return t.until(grown, "a size-changed above 80 px").then(function () { return t.sleep(100); }).then(function () {
      var tiles = t.$$(".tile");
      t.equal(tiles.map(function (b) { return b.querySelector(".name").textContent; }),
        t.sample.results.devices.devices.map(function (d) { return d.name; }), "tiles, in the order the server gave");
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

  S.scenario("H2 a tile opens its device with one tools/call; Back returns with none", { sample: "devices" }, function (t) {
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

  S.scenario("H3 message: the sentence and two candidates; a candidate opens like a tile", { sample: "message" }, function (t) {
    t.equal(t.text(".sentence"), "'switch' matches 2 devices; use the IP or MAC.", "sentence");
    t.equal(t.$$(".tile").length, 2, "candidate tiles");
    tileNamed(t, "Rack Switch").click();
    return t.until(function () { return t.text("h1") === "Rack Switch"; }, "the Rack Switch header").then(function () {
      t.equal(t.fromView("tools/call").map(function (m) { return m.params.arguments.device; }), [RACK], "tools/call");
      t.equal(t.fromView("ui/message").length, 0, "ui/message count");
    });
  });

  S.scenario("H3 messageOnly: the sentence alone", { sample: "messageOnly" }, function (t) {
    t.equal(t.text(".sentence"), "No device matches 'toaster'. Devices: Garage AP, Core Switch, Gateway, Hall AP.", "sentence");
    t.equal(t.$$(".tile").length, 0, "tiles");
    return Promise.resolve();
  });

  S.scenario("H4 text-only result: the text in place of the view, no error", { sample: "devices", flags: { textonly: true } }, function (t) {
    t.equal(t.text("#app pre"), "(the markdown answer for a 'devices' result)", "text shown");
    t.equal(t.$$(".tile").length, 0, "tiles");
    return Promise.resolve();
  });

  S.scenario("H5 console down, then refused: the screen stays, the status line says why", { sample: "devices" }, function (t) {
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

  S.scenario("serverTools not offered: tools/call is refused with -32601 and the screen stays", { sample: "devices", flags: { serverTools: false } }, function (t) {
    t.equal(t.answerTo(t.fromView("ui/initialize")[0].id).result.hostCapabilities.serverTools, undefined, "serverTools is not offered");
    tileNamed(t, "Core Switch").click();
    return t.until(function () { return !t.$("#status").hidden; }, "the status line").then(function () {
      var call = t.fromView("tools/call")[0];
      t.equal(t.answerTo(call.id).error.code, -32601, "the host's answer to that tools/call");
      t.equal(t.$$(".tile").length, 7, "the tiles stay");
      t.equal(t.text("#status"), "Could not refresh: Method not found.", "status");
    });
  });

  S.scenario("message not offered: ui/message is refused with -32601 and the status line says so", { sample: "hostile", flags: { message: false } }, function (t) {
    t.equal(t.answerTo(t.fromView("ui/initialize")[0].id).result.hostCapabilities.message, undefined, "message is not offered");
    t.button("Ask Claude why").click();
    return t.until(function () { return !t.$("#status").hidden; }, "the status line").then(function () {
      t.equal(t.answerTo(t.fromView("ui/message")[0].id).error.code, -32601, "the host's answer to that ui/message");
      t.equal(t.text("#status"), "Claude did not take the message.", "status");
    });
  });

  S.scenario("updateModelContext not offered: -32601, swallowed by the view", { sample: "core", flags: { updateModelContext: false } }, function (t) {
    t.equal(t.answerTo(t.fromView("ui/initialize")[0].id).result.hostCapabilities.updateModelContext, undefined, "updateModelContext is not offered");
    t.port(5).click();
    return t.until(function () { return t.fromView("ui/update-model-context").length === 2; }, "the context for port 5").then(function () {
      return t.sleep(100);
    }).then(function () {
      t.check(t.fromView("ui/update-model-context").every(function (m) { var a = t.answerTo(m.id); return a && a.error && a.error.code === -32601; }), "every context update got -32601");
      t.equal(t.port(5).getAttribute("aria-pressed"), "true", "port 5 selected");
      t.check(t.$("#status").hidden, "no status line");
    });
  });

  S.scenario("the host serves only what it offers: other tools refused, unknown methods -32601, ping answered", { sample: "devices" }, function (t) {
    var init = t.answerTo(t.fromView("ui/initialize")[0].id).result.hostCapabilities;
    t.equal(init, { serverTools: {}, message: { text: {} }, updateModelContext: { text: {} } }, "the capabilities offered by default");
    t.postFromView({ jsonrpc: "2.0", id: 9001, method: "tools/call", params: { name: "delete_network", arguments: {} } });
    t.postFromView({ jsonrpc: "2.0", id: 9002, method: "tools/call", params: { name: "device_diagnostics_faq", arguments: { device: FLEX } } });
    t.postFromView({ jsonrpc: "2.0", id: 9003, method: "ui/open-link", params: { url: "about:blank" } });
    t.postFromView({ jsonrpc: "2.0", id: 9004, method: "ping" });
    return t.until(function () { return [9001, 9002, 9003, 9004].every(function (id) { return t.answerTo(id); }); }, "four answers").then(function () {
      var refused = t.answerTo(9001);
      t.equal(refused.error && refused.error.code, -32000, "a tool not open to the view is refused");
      t.check(refused.result === undefined && /delete_network/.test(refused.error.message), "the refusal names the tool (" + JSON.stringify(refused) + ")");
      t.equal(t.answerTo(9002).result._meta["unifi-network/view"].device.name, "Desk Switch", "the view's own tool is answered");
      t.equal(t.answerTo(9003).error && t.answerTo(9003).error.code, -32601, "a method the host does not serve");
      t.equal(t.answerTo(9004).result, {}, "ping");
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

  S.scenario("H7 core: blocks, looks and marks, port 2 selected, its panel, context per selection", { sample: "core" }, function (t) {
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

  S.scenario("H8 gateway: header only", { sample: "gateway" }, function (t) {
    t.equal(t.text("h1"), "Gateway", "header");
    t.equal([t.$(".face"), t.$(".legend"), t.$(".panel")], [null, null, null], "no faceplate, legend or panel");
    t.equal(t.fromView("ui/update-model-context").map(function (m) { return m.params.content[0].text; }),
      ["The user is looking at Gateway (aa:00:00:00:00:04) in the device diagnostics view."], "context");
    return Promise.resolve();
  });

  S.scenario("H9 hostile: names are text; the messages carry the MAC and the exact question", { sample: "hostile" }, function (t) {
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

  S.scenario("H9 a refused ui/message says so in the status line", { sample: "hostile", flags: { nomessage: true } }, function (t) {
    t.button("Ask Claude why").click();
    return t.until(function () { return !t.$("#status").hidden; }, "the status line").then(function () {
      t.equal(t.text("#status"), "Claude did not take the message.", "status");
    });
  });

  function notSize(m) { return m.method !== "ui/notifications/size-changed"; }

  S.scenario("H10 Refresh: one tools/call, locked for 10 s, the selected port kept; hovering sends nothing", { sample: "core" }, function (t) {
    var before;
    t.port(5).click();
    return t.until(function () { return t.fromView("ui/update-model-context").length === 2; }, "the context for port 5").then(function () {
      // size-changed may land at any time as the frame settles; only messages a hover could cause count.
      before = t.fromView().filter(notSize).length;
      ["mouseover", "mouseenter", "mousemove"].forEach(function (type) { t.port(7).dispatchEvent(new MouseEvent(type, { bubbles: true })); });
      return t.sleep(200);
    }).then(function () {
      t.equal(t.fromView().filter(notSize).length, before, "hovering sends nothing");
      t.$("#refresh").click();
      t.check(t.$("#refresh").disabled, "Refresh is disabled at once");
      return t.until(function () { return t.fromView("tools/call").length === 1 && t.fromView("ui/update-model-context").length === 3; }, "the refreshed device");
    }).then(function () {
      t.equal(t.fromView("tools/call")[0].params.arguments, { device: CORE }, "tools/call arguments");
      t.equal(t.port(5).getAttribute("aria-pressed"), "true", "port 5 still selected");
      t.check(t.$("#refresh").disabled, "Refresh is still disabled after the answer");
      return t.sleep(9000); // real time: the tab must be in the foreground
    }).then(function () {
      t.check(t.$("#refresh").disabled, "Refresh is still disabled 9 s later");
      return t.until(function () { return !t.$("#refresh").disabled; }, "Refresh to come back", 3000);
    }).then(function () {
      t.equal(t.fromView("tools/call").length, 1, "tools/call count");
    });
  });

  S.scenario("H11 port 23: five names then +2 more, no trace; an unflagged port has no question and no note", { sample: "core" }, function (t) {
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
  S.scenario("a slow answer the user moved on from is dropped", { sample: "devices" }, function (t) {
    var core, desk;
    t.host.holdNextAnswer();
    tileNamed(t, "Core Switch").click();
    return t.until(function () { return t.host.held() === 1; }, "the Core Switch call, held").then(function () {
      core = t.fromView("tools/call")[0];
      tileNamed(t, "Desk Switch").click();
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

  S.byHand("H6 the theme blend and colours look right in each theme", "needs eyes: open the host page and switch the theme");
  S.byHand("H7 Tab reaches every port; Enter and Space select", "needs a real keyboard: synthetic key events do not activate buttons");
  S.byHand("H7 the port 2 panel matches the spec's sketch", "needs eyes");
  S.byHand("H8 blocks wrap cleanly at 320 px", "needs eyes (the scripted check covers scroll width, that every port is drawn and that each one opens its panel)");
})(window.SelfTest);

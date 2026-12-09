/* The view-host's self-test (?selftest=1). Development only, never served. It loads the view's scenarios from
   selftest/<view>.js, which register through window.SelfTest (scenario, real, byHand, table). It plays the host over
   postMessage for each scenario, in a fresh frame each time, and asserts on the messages both ways and on the frame's
   DOM; then it runs table cases on the bridge's pure functions (createApp.pure). Every scenario runs in both themes,
   unless ?theme= names one. A view with no scenarios fails. The frames are sandboxed "allow-scripts allow-same-origin"
   so the test can read their DOM: that is for this page only, never for a host.

   The tab must stay in the foreground: H10 waits out the view's real 10 s Refresh lock, and a background tab's timers
   are throttled.

   Self-test-only hooks, never in a served page: a scenario's "clock" scales every setTimeout in its frame (0.01 turns
   the bridge's 60 s into 0.6 s), and its "patch" rewrites the page's text before it loads ([from, to] pairs, each
   "from" found exactly once), for example to add a COMPAT entry or to take a page rule out and show what is left. Its
   "coarse" forces the page's coarse-pointer rules on (ViewHost.coarse), since a script cannot give a desktop browser
   a coarse pointer; where a pointer really is coarse, the scenarios file leaves it off and the page runs as served.
   (The same rules also come on at the host's word, deviceCapabilities.touch, which needs no hook: a scenario's
   "context" says it.) ?only=<text> runs only the scenarios whose name contains it.

   A scenario's "context" (an object, or a function of the theme that returns one) goes into the host context the
   handshake carries, over the host's own fields; t.host.contextChanged(fields) sends a change later. The host moves
   the view between display modes when the view asks and the scenario's flags offer the mode, or when the scenario
   says so (t.host.display(mode), the host's own button); t.settings.full = { width, height } is the size it gives a
   full-screen view, else the window's.

   Scripted input: the bridge takes only the user's own input (isTrusted), for its gesture latch and for a click that
   asks for another display mode, and every event a script makes is untrusted. So that a scenario can act as the user,
   the runner patches each frame's copy of the bridge to take an event the self-test marked as well (MARKED below):
   t.tap, t.key and t.activate mark the events they dispatch, and a bare click() is never marked. A scenario with
   { trusted: true } runs the bridge as served, where no scripted event counts. Real-input scenarios (S.real) also run
   it as served: they run only with ?input=real, and each waits for input from outside the page (a person, or a
   browser driver's click or key press, which are trusted), saying what to do in #prompt and in
   window.SELFTEST.prompt. A normal run lists them as manual.

   Results: a table (scenario, theme, result, detail) and a summary line, also left in window.SELFTEST for a headless
   runner ({ done, passed, failed, manual, rows, prompt }). */
(function () {
  "use strict";
  var p = ViewHost.params(location.search);
  if (!p.selftest) return;
  var view = p.view;
  var themes = p.theme ? [p.theme] : ["dark", "light"];
  var only = p.query.get("only");
  var realInput = p.query.get("input") === "real";
  var section = document.getElementById("selftest");
  section.hidden = false;

  var scenarios = [], reals = [], manual = [], tables = [];
  window.SelfTest = {
    /* A scripted check. options: { sample, width, flags, hostName, context, clock, patch, coarse, start, trusted }; start(t) says when the
       view is ready for fn (by default: the host's result is drawn). fn(t) returns a promise and calls t.check /
       t.equal. */
    scenario: function (name, options, fn) { if (!only || name.indexOf(only) >= 0) scenarios.push({ name: name, options: options, fn: fn }); },
    /* A check driven by real input from outside the page (?input=real only): the bridge as served, and fn(t) calls
       t.prompt(what to do) and waits for it. how says, for the manual list, what the driver does. */
    real: function (name, options, how, fn) {
      var o = {};
      Object.keys(options).forEach(function (k) { o[k] = options[k]; });
      o.trusted = true;
      if (!only || name.indexOf(only) >= 0) reals.push({ name: name, options: o, fn: fn, how: how });
    },
    /* A check that needs eyes: listed, never run. */
    byHand: function (name, why) { manual.push({ name: name, why: why }); },
    /* Table cases on one of createApp.pure's functions: rows of [arguments, expected]. */
    table: function (name, rows) { tables.push({ name: name, rows: rows }); },
  };

  /* --- the run ----------------------------------------------------------------------------------------------------- */

  var results = { done: false, passed: 0, failed: 0, manual: 0, rows: [], prompt: null };
  window.SELFTEST = results;
  var summary = document.createElement("p");
  summary.id = "summary";
  summary.textContent = "Self-test running…";
  var prompt = document.createElement("p");
  prompt.id = "prompt";
  prompt.setAttribute("role", "status");
  prompt.hidden = true;
  section.appendChild(prompt);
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
     scenario that caused it. Only the self-test's copy of the page carries it, and a page it cannot go into fails. */
  var RECORDER = "window.__selftestErrors=[];window.addEventListener('error',function(e){__selftestErrors.push(String(e.message))});" +
    "window.addEventListener('unhandledrejection',function(e){__selftestErrors.push('unhandled rejection: '+String(e.reason&&e.reason.message||e.reason))});";
  /* The clock hook: every setTimeout in the frame waits scale times as long. */
  function clockHook(scale) {
    if (typeof scale !== "number" || !(scale > 0)) throw new Error("A scenario's clock must be a positive number.");
    return "(function(s){var later=window.setTimeout;window.setTimeout=function(f,ms){return later.call(window,f,(ms||0)*s);};})(" + scale + ");";
  }
  /* What the bridge takes for the user's own input as served, and as the runner's frames have it (see the header). */
  var TRUSTED_ONLY = "function own(event) { return isObject(event) && event.isTrusted === true; }";
  var MARKED = "function own(event) { return isObject(event) && (event.isTrusted === true || event.selftestUser === true); }";
  function instrument(html, options) {
    if (options.coarse) html = ViewHost.coarse(html);
    var patches = (options.trusted ? [] : [[TRUSTED_ONLY, MARKED]]).concat(options.patch || []);
    patches.forEach(function (pair) {
      var found = html.split(pair[0]).length - 1;
      if (found !== 1) throw new Error("the patch's text occurs " + found + " times in the page: " + pair[0]);
      html = html.replace(pair[0], function () { return pair[1]; });
    });
    var script = "<script>" + RECORDER + (options.clock !== undefined ? clockHook(options.clock) : "") + "</" + "script>";
    var out = html.replace("<head>", function () { return "<head>" + script; });
    if (out === html) throw new Error("The page has no <head> for the error recorder.");
    return out;
  }

  function sleep(ms) { return new Promise(function (resolve) { setTimeout(resolve, ms); }); }
  function marked(event) { event.selftestUser = true; return event; }
  /* node.click(), with the click it makes marked as the user's for the handlers on its way down to the node and on the
     node. The mark goes on at the window, after the bridge's own listener there has seen the click unmarked: so the
     gesture latch still opens only on the press or the key that came before it. */
  function userClick(node) {
    var view = node.ownerDocument.defaultView;
    view.addEventListener("click", marked, true);
    try { node.click(); } finally { view.removeEventListener("click", marked, true); }
  }

  function runScenario(s, theme, html) {
    var frame = document.createElement("iframe");
    frame.setAttribute("sandbox", "allow-scripts allow-same-origin");
    frame.title = s.name;
    frame.style.width = (s.options.width || 760) + "px";
    frame.style.height = "80px";
    stage.textContent = "";
    stage.appendChild(frame);
    document.body.className = theme;
    var flags = {};
    ViewHost.FLAGS.forEach(function (k) { flags[k] = ViewHost.DEFAULTS[k]; });
    Object.keys(s.options.flags || {}).forEach(function (k) {
      if (ViewHost.FLAGS.indexOf(k) < 0) throw new Error("The scenario '" + s.name + "' sets an unknown flag '" + k + "'.");
      flags[k] = s.options.flags[k];
    });
    var settings = { sample: s.options.sample, theme: theme, hostName: s.options.hostName || ViewHost.HOST_NAME, flags: flags,
      context: typeof s.options.context === "function" ? s.options.context(theme) : s.options.context };
    var host = ViewHost.Host(frame, view, function () { return settings; });
    var failures = [], copies = [];

    var t = {
      theme: theme, other: theme === "dark" ? "light" : "dark", frame: frame, host: host, flags: flags, settings: settings,
      sample: window.SAMPLES[view],
      /* Replay another transcript result in a separate mount of the same served page, on the same origin. */
      copy: async function (model) {
        var other = document.createElement("iframe");
        other.setAttribute("sandbox", "allow-scripts allow-same-origin");
        other.style.width = frame.style.width;
        stage.appendChild(other);
        var otherHost = ViewHost.Host(other, view, function () { return Object.assign({}, settings, { model: model }); });
        copies.push({ frame: other, host: otherHost });
        otherHost.load(instrument(html, s.options));
        await t.until(function () {
          var app = other.contentDocument.querySelector("#app");
          return app && !app.hasAttribute("aria-busy");
        }, "the second copy to draw its result");
        return { doc: other.contentDocument, host: otherHost };
      },
      doc: function () { return frame.contentDocument; },
      $: function (selector) { return frame.contentDocument.querySelector(selector); },
      $$: function (selector) { return Array.prototype.slice.call(frame.contentDocument.querySelectorAll(selector)); },
      text: function (selector) { var n = frame.contentDocument.querySelector(selector); return n ? n.textContent : null; },
      sleep: sleep,
      /* Messages from the view, optionally one method's only. */
      fromView: function (method) {
        return host.log.filter(function (e) { return e.direction === "in" && (!method || e.message.method === method); }).map(function (e) { return e.message; });
      },
      /* The view's answer to the host's request with this id (host.request), or null while it has not sent one. */
      replyTo: function (id) {
        var back = host.log.filter(function (e) { return e.direction === "in" && e.message.method === undefined && e.message.id === id; });
        return back.length ? back[0].message : null;
      },
      /* Whether the host has sent the call's result yet. */
      resultSent: function () { return host.log.some(function (e) { return e.direction === "out" && e.message.method === "ui/notifications/tool-result"; }); },
      /* The user's press, then the click it makes: the pointerdown is marked as the user's (the header), and so is the
         click, for the page's handlers (userClick above). key() does the same with a key, and activate() is a click
         with no press or key before it, as an assistive technology's default action fires: a marked mousedown, mouseup
         and click. Under { trusted: true } none of them counts. */
      tap: function (node) {
        node.dispatchEvent(marked(new frame.contentWindow.PointerEvent("pointerdown", { bubbles: true, cancelable: true })));
        userClick(node);
      },
      key: function (node) {
        node.dispatchEvent(marked(new frame.contentWindow.KeyboardEvent("keydown", { key: "Enter", bubbles: true, cancelable: true })));
        userClick(node);
      },
      activate: function (node) {
        ["mousedown", "mouseup", "click"].forEach(function (type) {
          node.dispatchEvent(marked(new frame.contentWindow.MouseEvent(type, { bubbles: true, cancelable: true, detail: 1 })));
        });
      },
      /* Real-input scenarios: what the driver is to do now (null when nothing). */
      prompt: function (text) {
        results.prompt = text;
        prompt.textContent = text ? "Waiting for real input (" + s.name + ", " + theme + "): " + text : "";
        prompt.hidden = !text;
      },
      /* The host's answer to the request with this id (a result or an error), or null while it has not sent one. */
      answerTo: function (id) {
        var out = host.log.filter(function (e) { return e.direction === "out" && e.message.method === undefined && e.message.id === id; });
        return out.length ? out[0].message : null;
      },
      /* The order in which the host answered these request ids. */
      answerOrder: function (ids) {
        return host.log.filter(function (e) { return e.direction === "out" && e.message.method === undefined && ids.indexOf(e.message.id) >= 0; })
          .map(function (e) { return e.message.id; });
      },
      /* Posts a message to the host from inside the frame, as the view would: a request the view itself never makes. */
      postFromView: function (message) {
        var script = frame.contentDocument.createElement("script");
        script.textContent = "parent.postMessage(" + JSON.stringify(message) + ", \"*\");";
        frame.contentDocument.body.appendChild(script);
        script.remove();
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

    var start = s.options.start || function () {
      return t.fromView("ui/notifications/initialized").length === 1 && t.resultSent() && t.$("#app") && t.$("#app").getAttribute("aria-busy") !== "true";
    };
    try { host.load(instrument(html, s.options)); }
    catch (e) { host.dispose(); report(s.name, theme, "fail", e.message); return Promise.resolve(); }
    return t.until(function () { return start(t); }, "the view to be ready for the scenario")
      .then(function () { return sleep(150); }) // messages the first render posted are delivered asynchronously
      .then(function () { return s.fn(t); })
      .then(function () {}, function (error) { failures.push(error && error.message ? error.message : String(error)); })
      .then(function () {
        var errors = frame.contentWindow && frame.contentWindow.__selftestErrors;
        if (!Array.isArray(errors)) failures.push("the error recorder is missing from the frame");
        else errors.forEach(function (e) { failures.push("error in the view: " + e); });
        t.prompt(null);
        copies.forEach(function (copy) {
          copy.frame.contentWindow.__selftestErrors.forEach(function (e) { failures.push("error in the second copy: " + e); });
          copy.host.dispose();
          copy.frame.remove();
        });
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
      names.length === 0 ? "createApp.pure is empty" : untested.length ? "no cases for " + untested.join(", ") : names.join(", "));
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
    return Promise.all([ViewHost.readPage(view), ViewHost.readBridge()]).then(function (parts) {
      var bridge = parts[1], html;
      html = parts[0];
      var chain = Promise.resolve();
      if (realInput) { // only the real-input scenarios
        if (reals.length === 0) return report("selftest/" + view + ".js registers real-input scenarios", "-", "fail", "none ran");
        themes.forEach(function (theme) {
          reals.forEach(function (s) { chain = chain.then(function () { return runScenario(s, theme, html); }); });
        });
        return chain;
      }
      runSplice(bridge);
      runTables(bridge);
      if (scenarios.length === 0) return report("selftest/" + view + ".js registers scenarios", "-", "fail", "no scenario ran for this view");
      themes.forEach(function (theme) {
        scenarios.forEach(function (s) { chain = chain.then(function () { return runScenario(s, theme, html); }); });
      });
      return chain.then(function () {
        manual.forEach(function (m) { report(m.name, "both", "manual", m.why); });
        reals.forEach(function (s) { report(s.name, "both", "manual", "real input: run ?selftest=1&input=real and " + s.how); });
      });
    }, function (error) {
      report("read the view and the bridge", "-", "fail", error.message + " Serve the repository root over HTTP (any static file server).");
    }).then(null, function (error) {
      report("the run", "-", "fail", error && error.message ? error.message : String(error));
    });
  }

  function finish() {
    results.done = true;
    summary.textContent = "Self-test " + (results.failed === 0 ? "PASSED" : "FAILED") + ": " + results.passed + " passed, " +
      results.failed + " failed, " + results.manual + " manual (" + view + ", " + themes.join(" and ") + (only ? ", only '" + only + "'" : "") +
      (realInput ? ", real input" : "") + ").";
    document.title = (results.failed === 0 ? "PASS " : "FAIL ") + results.passed + "/" + (results.passed + results.failed) + " view self-test";
  }

  if (p.problem) {
    report("the page's query", "-", "fail", p.problem);
    return finish();
  }
  // The view's scenarios: a file per view, so this runner stays the same for every view.
  var script = document.createElement("script");
  script.src = "selftest/" + view + ".js";
  script.onload = function () { run().then(finish); };
  script.onerror = function () {
    report("load selftest/" + view + ".js", "-", "fail", "every view needs a scenarios file");
    finish();
  };
  document.body.appendChild(script);
})();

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
   t.tap, t.key, t.activate and t.type mark the events they dispatch, and a bare click() is never marked. A scenario with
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

  /* One pixel of a node as the eye gets it, as [r, g, b], worked out on a canvas: the ground, then every element from
     <html> down to the node painted over it, each with its own opacity applied to itself and to all that is inside it
     (as a browser composites it: a group, then the group at that opacity), and last, when withInk, the node's text
     colour. So text dimmed by an opacity on itself or on anything around it is measured as dim as it shows. A colour
     the canvas cannot read paints nothing. */
  function pixel(node, ground, withInk) {
    var chain = [];
    for (var n = node; n && n.nodeType === 1; n = n.parentNode) chain.unshift(n);
    function dot() { var canvas = document.createElement("canvas"); canvas.width = canvas.height = 1; return canvas; }
    function fill(canvas, colour) {
      var c = canvas.getContext("2d");
      c.fillStyle = "rgba(0, 0, 0, 0)";
      c.fillStyle = colour;
      c.fillRect(0, 0, 1, 1);
    }
    function group(i) { // chain[i] and what is inside it, on nothing
      var canvas = dot();
      fill(canvas, getComputedStyle(chain[i]).backgroundColor);
      if (i + 1 < chain.length) layer(canvas, i + 1);
      else if (withInk) fill(canvas, getComputedStyle(node).color);
      return canvas;
    }
    function layer(onto, i) {
      var c = onto.getContext("2d");
      c.globalAlpha = Number(getComputedStyle(chain[i]).opacity);
      c.drawImage(group(i), 0, 0);
      c.globalAlpha = 1;
    }
    var base = dot();
    fill(base, ground);
    layer(base, 0);
    return Array.prototype.slice.call(base.getContext("2d").getImageData(0, 0, 1, 1).data, 0, 3);
  }
  function luminance(rgb) {
    var l = rgb.map(function (v) { v /= 255; return v <= 0.03928 ? v / 12.92 : Math.pow((v + 0.055) / 1.055, 2.4); });
    return 0.2126 * l[0] + 0.7152 * l[1] + 0.0722 * l[2];
  }
  /* The WCAG contrast of a node's text against everything painted behind it, down to the ground the host says it has. */
  function contrast(node, ground) {
    var a = luminance(pixel(node, ground, false)), b = luminance(pixel(node, ground, true));
    return (Math.max(a, b) + 0.05) / (Math.min(a, b) + 0.05);
  }

  var scenarios = [], reals = [], manual = [], tables = [], fixtures = [];
  window.SelfTest = {
    contrast: contrast,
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
    /* A check on createApp.pure that a table cannot state: fn(pure) returns what is wrong, [] when nothing is. */
    fixture: function (name, fn) { fixtures.push({ name: name, fn: fn }); },
    /* The control that asks for full screen goes once the view is there. The focus it had then stays in the view: on the
       heading, in sight, through a redraw too, and never on the page as a whole. */
    fullViewFocus: async function (t) {
      function at() { var a = t.doc().activeElement; return a === t.doc().body ? "nothing" : a.tagName + " " + a.textContent; }
      var title = "H1 " + t.text("h1");
      t.button("Open full view").focus();
      t.key(t.button("Open full view"));
      await t.until(function () { return t.doc().documentElement.dataset.display === "fullscreen"; }, "full screen");
      await t.sleep(150);
      t.equal(at(), title, "the focus once the view is full screen");
      var r = t.$("h1").getBoundingClientRect();
      t.check(r.top >= 0 && r.bottom <= t.frame.contentWindow.innerHeight, "the heading is in sight");
      t.equal(t.$("h1").getAttribute("tabindex"), "-1", "the heading is no stop of its own for Tab");
      t.host.themeChanged(t.other);
      t.host.contextChanged({ locale: "en-GB" });
      await t.sleep(150);
      t.equal(at(), title, "the focus after the host redraws the view");
    },
    /* A host that keeps the view where it is (moderefuse): the card says so, and its button stays free, with the focus.
       Asked again, and opened this time, the view has nothing left of the refusal. */
    refusedFullView: async function (t) {
      var KEPT = "The host kept this view where it is.";
      t.button("Open full view").focus();
      t.tap(t.button("Open full view"));
      await t.until(function () { return t.text("#status") === KEPT; }, "the sentence");
      await t.sleep(60);
      var b = t.button("Open full view");
      t.check(t.doc().documentElement.dataset.display !== "fullscreen" && b.getAttribute("aria-disabled") !== "true" && t.doc().activeElement === b, "still the card, the button free and focused");
      t.flags.moderefuse = false;
      t.tap(b);
      await t.until(function () { return t.doc().documentElement.dataset.display === "fullscreen"; }, "the host opens it the second time");
      await t.sleep(60);
      t.equal([t.text("#status"), t.fromView("ui/request-display-mode").length], ["", 2], "nothing is left of the refusal");
    },
    /* The same refusal, then the host's own control opens the view: the sentence is no longer true, and goes. */
    refusedThenExpanded: async function (t) {
      t.tap(t.button("Open full view"));
      await t.until(function () { return t.text("#status") === "The host kept this view where it is."; }, "the sentence");
      t.host.display("fullscreen");
      await t.until(function () { return t.doc().documentElement.dataset.display === "fullscreen"; }, "the host's own Expand");
      await t.sleep(60);
      t.equal(t.text("#status"), "", "nothing is left of the refusal");
    },
    /* A host locale the browser does not know costs only the locale (D13): the time stays in the host's zone. */
    unknownLocale: function (iso, zone) {
      return async function (t) {
        var line = t.text(".stamp"), at = typeof iso === "function" ? iso(t) : iso;
        var clock = new Date(at).toLocaleString(undefined, { timeZone: zone, hour: "numeric", minute: "2-digit" });
        t.check(line.indexOf(clock) > 0 && line.indexOf("UTC") < 0, "the time in " + zone + ", " + clock + ": " + line);
      };
    },
    /* The controls in a table's rows that the sticky header still covers once they take the focus, as Shift+Tab gives
       it: each is first scrolled to lie just under the header, at the top edge of what scrolls (box, else the
       document), then focused, which is when the browser brings it into sight. [] when none is. */
    underHeader: function (t, box) {
      var covered = [], scroller = getComputedStyle(box).overflowY === "auto" ? box : t.doc().scrollingElement;
      t.$$("tbody button").reverse().forEach(function (b) {
        // What stays put is each th in a wide table, and the whole thead where the rows are blocks.
        var thead = b.closest("table").querySelector("thead"), header = getComputedStyle(thead).position === "sticky" ? thead : thead.querySelector("th");
        t.doc().activeElement.blur();
        for (var i = 0; i < 2; i++) scroller.scrollTop += b.getBoundingClientRect().top - Math.max(0, header.getBoundingClientRect().top) - 2;
        b.focus();
        var head = header.getBoundingClientRect(), r = b.getBoundingClientRect();
        if (r.top < head.bottom - 1 || r.top < 0) covered.push(b.textContent + " at y " + Math.round(r.top) + ", header to y " + Math.round(head.bottom));
      });
      return covered;
    },
    /* The controls in box whose 2 px focus ring, drawn 2 px off, a side of the scrolling box cuts. */
    ringCut: function (t, box) {
      var b = box.getBoundingClientRect(), left = b.left + box.clientLeft, right = left + box.clientWidth;
      return Array.prototype.filter.call(box.querySelectorAll("button"), function (n) {
        var r = n.getBoundingClientRect();
        return r.width > 0 && (r.left - 4 < left - 0.1 || r.right + 4 > right + 0.1);
      }).map(function (n) { return n.textContent; });
    },
    /* What the CSV scenarios share (H35-H37). */
    csv: {
      TIMED_OUT: "The download couldn't be confirmed. If a save dialog is open, finish or close it.",
      /* The file name D7 gives a kind of export read at builtAt: unifi-<kind>-<yyyyMMdd-HHmm>.csv, in UTC. */
      name: function (kind, builtAt) {
        var d = new Date(builtAt);
        function two(n) { return String(n).padStart(2, "0"); }
        return "unifi-" + kind + "-" + d.getUTCFullYear() + two(d.getUTCMonth() + 1) + two(d.getUTCDate()) + "-" + two(d.getUTCHours()) + two(d.getUTCMinutes()) + ".csv";
      },
      /* The view's downloads, and the file of the i-th, as the host received it. */
      downloads: function (t) { return t.fromView("ui/download-file"); },
      file: function (t, i) { return t.fromView("ui/download-file")[i].params.contents[0].resource; },
      /* The real csv, from the frame's own bridge. */
      build: function (t, headers, rows) { return t.frame.contentWindow.createApp.pure.csv(headers, rows); },
      /* The sample's hostile cells, as a file must hold them: the formula ones prefixed with ', the plain ones only
         quoted, " doubled in both; the BOM first (copied: none, as the copy path hands the text on), and CRLF last.
         rows: the file's row count, header included. */
      safe: function (t, text, cells, rows, copied) {
        function quoted(c) { return "\"" + c.replace(/"/g, "\"\"") + "\""; }
        if (copied) t.check(text.charAt(0) === "\"", "copied text starts with the first header, no BOM");
        else t.check(text.charAt(0) === "\uFEFF", "the BOM comes first");
        t.check(text.slice(-2) === "\r\n", "the last row ends in CRLF");
        t.equal(text.split("\r\n").length - 1, rows, "a CRLF ends each row, and none is inside a cell");
        cells.formula.forEach(function (c) { t.check(text.indexOf("\"'" + quoted(c).slice(1)) >= 0, "prefixed and quoted: " + JSON.stringify(c)); });
        t.check(text.includes(quoted(cells.multiline[1])) && !text.includes(quoted(cells.multiline[0])), "a later line keeps its formula guard");
        cells.plain.forEach(function (c) {
          t.check(text.indexOf(quoted(c)) >= 0 && text.indexOf("\"'" + quoted(c).slice(1)) < 0, "only quoted: " + JSON.stringify(c));
        });
      },
      /* The frame's clipboard, replaced: writeText records what it is given and succeeds (works) or is refused. */
      clipboard: function (t, works) {
        var written = [], win = t.frame.contentWindow;
        Object.defineProperty(win.navigator, "clipboard", { configurable: true, value: works === null ? undefined : {
          writeText: function (text) { written.push(text); return works ? win.Promise.resolve() : win.Promise.reject(new win.Error("Write permission denied.")); },
        } });
        return written;
      },
      /* document.execCommand, replaced: records the command and answers works. */
      exec: function (t, works) {
        var calls = [];
        t.doc().execCommand = function (command) { calls.push(command); return works; };
        return calls;
      },
      /* The frame's clipboard, replaced by one whose writeText waits: it records what it is given, and the scenario
         settles the i-th call later (resolve(i) or reject(i)), as a browser does once the user answers its prompt. */
      heldClipboard: function (t) {
        var win = t.frame.contentWindow, held = { written: [], settle: [] };
        Object.defineProperty(win.navigator, "clipboard", { configurable: true, value: {
          writeText: function (text) {
            held.written.push(text);
            return new win.Promise(function (resolve, reject) { held.settle.push({ resolve: resolve, reject: reject }); });
          },
        } });
        held.resolve = function (i) { held.settle[i || 0].resolve(); };
        held.reject = function (i) { held.settle[i || 0].reject(new win.Error("Write permission denied.")); };
        return held;
      },
      /* A text's UTF-8 bytes, as two-digit hex separated by spaces: what a file of it holds. */
      hex: function (text) {
        return Array.prototype.map.call(new TextEncoder().encode(text), function (b) { return (b < 16 ? "0" : "") + b.toString(16).toUpperCase(); }).join(" ");
      },
      /* A box of CSV as its value reads: the browser turns CRLF, and a lone CR, into LF. */
      value: function (text) { return text.replace(/\r\n?/g, "\n"); },
      /* Where a status sentence shows: the innermost element whose text is exactly text and whose box is bigger than the
         1 px of a live region kept out of sight; null when none shows it. */
      shown: function (t, text) {
        var all = Array.prototype.filter.call(t.doc().body.querySelectorAll("*"), function (n) {
          var r = n.getBoundingClientRect();
          return n.textContent.trim() === text && r.width > 2 && r.height > 2;
        });
        return all.filter(function (n) { return !all.some(function (m) { return m !== n && n.contains(m); }); })[0] || null;
      },
      /* Whether text is read out once: one element holds it outside what is hidden from assistive technology. */
      readOnce: function (t, text) {
        var all = Array.prototype.filter.call(t.doc().body.querySelectorAll("*"), function (n) {
          return n.textContent.trim() === text && !n.closest("[aria-hidden=true]");
        });
        return all.filter(function (n) { return !all.some(function (m) { return m !== n && n.contains(m); }); }).length === 1;
      },
      /* The sentence shows beside control (its box at most 40 px above or below the control's), inside the frame's
         viewport, and is read out once. */
      beside: function (t, text, control) {
        var node = window.SelfTest.csv.shown(t, text), view = t.frame.contentWindow;
        t.check(!!node, "the sentence shows: " + text);
        if (!node || !control) return;
        var r = node.getBoundingClientRect(), c = control.getBoundingClientRect();
        t.check(r.top < c.bottom + 40 && r.bottom > c.top - 40, "beside its control: sentence at y " + Math.round(r.top) + ", control at y " + Math.round(c.top));
        t.check(r.top >= 0 && r.bottom <= view.innerHeight + 0.5, "in sight: y " + Math.round(r.top) + " to " + Math.round(r.bottom) + " of " + view.innerHeight);
        t.check(window.SelfTest.csv.readOnce(t, text), "read out once: " + text);
      },
      KEYS: "Press Ctrl+C (or Cmd+C) to copy.", KEYS_ALL: "Click in the box, press Ctrl+A, then Ctrl+C (Cmd on a Mac).",
      FINGER: "Touch and hold the selected text, then choose Copy.", FINGER_ALL: "Touch and hold the text in the box, choose Select all, then Copy.",
      /* While the host has not answered a download, the sentence beside the control says what the page waits for. The
         scenario's host never answers (downloadnever): the answer is sent here. */
      waits: async function (t) {
        var C = window.SelfTest.csv;
        t.tap(t.button("Export CSV"));
        await t.until(function () { return C.downloads(t).length === 1; }, "the request");
        await t.sleep(60);
        t.equal(t.text("#status"), "Waiting for the host to save the file\u2026", "what the page waits for");
        C.beside(t, "Waiting for the host to save the file\u2026", t.button("Export CSV"));
        t.host.send({ jsonrpc: "2.0", id: C.downloads(t)[0].id, result: {} });
        await t.until(function () { return t.text("#status") === "Download started."; }, "the answer's sentence in its place");
      },
      /* Where the copy is left to the user, the sentence fits what they have: a finger (the host's word, on a device that
         cannot hover) has no Ctrl key; a laptop that can also be touched does. */
      byHand: async function (t) {
        var C = window.SelfTest.csv;
        async function says(sentence, what) {
          t.tap(t.button("Copy CSV"));
          await t.until(function () { return t.text("#status") !== ""; }, what);
          t.equal(t.text("#status"), sentence, what);
          C.beside(t, sentence, t.button("Copy CSV"));
        }
        C.clipboard(t, null);
        C.exec(t, false);
        await says(C.KEYS, "a mouse and a keyboard, the text selected");
        t.host.contextChanged({ deviceCapabilities: { touch: true, hover: false } });
        await t.until(function () { return t.doc().documentElement.dataset.touch === "1"; }, "a phone");
        await says(C.FINGER, "a finger, the text selected");
        var held = C.heldClipboard(t);
        t.tap(t.button("Copy CSV"));
        await t.until(function () { return held.written.length === 1; }, "the clipboard asked");
        t.button("Copy CSV").focus();
        held.reject(0);
        await t.until(function () { return t.text("#status") !== ""; }, "the refusal");
        t.equal(t.text("#status"), C.FINGER_ALL, "a finger, the text no longer selected");
        t.host.contextChanged({ deviceCapabilities: { touch: true, hover: true } });
        await t.sleep(60);
        C.clipboard(t, null);
        await says(C.KEYS, "a laptop with a touch screen");
      },
      /* After a copy that worked the keyboard is back on the control, with the box still open under it, unless the user
         had put it elsewhere by then. */
      returned: function (t) {
        var area = t.$("textarea.copy");
        t.check(t.doc().activeElement === t.button("Copy CSV"), "the focus is back on Copy CSV");
        t.check(!!area && !area.hidden && area.value.length > 0, "the box stays open");
      },
      /* Whether the box holds the focus with all its text selected. */
      selected: function (t, box) { return t.doc().activeElement === box && box.selectionStart === 0 && box.selectionEnd === box.value.length && box.value.length > 0; },
    },
  };

  var first = { builtAt: "2026-12-08T10:00:00.001Z", seq: 1, instance: "0000000000000001" };
  function changed(fields) { return Object.assign({}, first, fields); }
  window.SelfTest.table("younger", [
    [[changed({ builtAt: "2026-12-08T10:00:00.002Z" }), first], true],
    [[changed({ builtAt: "2026-12-08T10:00:00.000Z", seq: 9 }), first], false],
    [[changed({ seq: 2 }), first], true],
    [[changed({ tie: "b" }), changed({ tie: "a" })], true],
    [[first, changed({ tie: "a" })], false],
    [[changed({ tie: "a" }), first], false],
    [[changed({ instance: "0000000000000002" }), first], false],
    [[first, first], false],
  ]);

  var C = "--color-text-primary";
  window.SelfTest.table("safeStyleValue", [
    // taken: plain values and the functions that load nothing
    [[C, "#141413"], true],
    [["--color-background-primary", "light-dark(#ffffff, #262624)"], true],
    [["--color-border-primary", "light-dark(rgba(31, 30, 29, 0.4), rgba(222, 220, 209, 0.4))"], true],
    [["--color-ring-primary", "rgb(44 132 219)"], true],
    [[C, "hsl(210 70% 50% / 0.5)"], true],
    [[C, "hsla(210, 70%, 50%, 0.5)"], true],
    [[C, "oklch(0.7 0.1 250)"], true],
    [[C, "oklab(0.7 0.1 -0.1)"], true],
    [[C, "color-mix(in srgb, red 40%, blue)"], true],
    [["--border-radius-md", "calc(4px + 0.25rem)"], true],
    [[C, "var(--color-text-secondary)"], true],
    [[C, "RGB(1 2 3)"], true], // CSS function names are not case-sensitive
    [[C, "Light-Dark(#111, #eee)"], true],
    [[C, "banana"], true], // not a colour, but nothing that loads: whether it is a usable colour is asked elsewhere
    [["--font-sans", "Anthropic Sans, system-ui, sans-serif"], true],
    [["--font-weight-normal", "400"], true],
    [["--border-width-regular", "0.5px"], true],
    [["--shadow-sm", "0 1px 2px rgba(0, 0, 0, 0.05)"], true],
    [["--color-x9-y", "red"], true],
    [[C, new Array(201).join("a")], true], // 200 characters
    // refused: anything that loads, by any spelling
    [[C, "url(x)"], false],
    [[C, "URL(x)"], false],
    [[C, "Url(x)"], false],
    [["--color-background-primary", "red url(x)"], false],
    [[C, "image-set(x 1x)"], false],
    [[C, "-webkit-image-set(x 1x)"], false],
    [[C, "image(x)"], false],
    [[C, "cross-fade(x, y)"], false],
    [[C, "element(#a)"], false],
    [[C, "paint(x)"], false],
    [[C, "src(x)"], false],
    [[C, "local(x)"], false],
    [[C, "expression(alert(1))"], false],
    [[C, "attr(data-x)"], false],
    [[C, "env(safe-area-inset-top)"], false],
    [[C, "linear-gradient(red, blue)"], false],
    [[C, "min(1px, 2px)"], false],
    // ... nor hidden inside a function that is taken, or behind one
    [[C, "var(--a, url(x))"], false],
    [[C, "light-dark(url(x), red)"], false],
    [[C, "color-mix(in srgb, image-set(x 1x), red)"], false],
    [[C, "var(--a)url(x)"], false],
    [[C, "calc(1px)expression(1)"], false],
    // the name before "(" is everything up to it: a longer one, a spaced one and a bare "(" are not on the list
    [[C, "xrgb(1 2 3)"], false],
    [[C, "my-var(--a)"], false],
    [[C, "var_(--a)"], false],
    [[C, "9var(--a)"], false],
    [[C, "rgb (1 2 3)"], false],
    [[C, "(1px)"], false],
    [[C, "calc((1px + 2px) * 2)"], false],
    [[C, "u/**/rl(x)"], false],
    // nothing that ends the declaration, starts another, or escapes
    [[C, "red; background: url(x)"], false],
    [[C, "red;"], false],
    [[C, "red} html{background:red"], false],
    [[C, "{"], false],
    [[C, "red</style><b>x"], false],
    [[C, "a>b"], false],
    [[C, "\\75rl(x)"], false],
    [[C, "red\\"], false],
    [[C, "@import x"], false],
    [["--font-sans", "'Font', serif"], false],
    [["--font-sans", "\"Font\", serif"], false],
    // a value must be a string, not blank, of at most 200 characters
    [[C, ""], false],
    [[C, "   "], false],
    [[C, "\n\t"], false],
    [[C, new Array(202).join("a")], false],
    [[C, 5], false],
    [[C, null], false],
    [[C], false],
    [[C, ["red"]], false],
    [[C, { toString: 1 }], false],
    // the name: one of the four families, lower case, nothing else
    [["color", "red"], false],
    [["--colour-text", "red"], false],
    [["--color", "red"], false],
    [["--color-", "red"], false],
    [["--Color-text-primary", "red"], false],
    [["--color-Text", "red"], false],
    [["--color-x y", "red"], false],
    [["--color-x;background", "red"], false],
    [["--color-x\n", "red"], false],
    [[" --color-x", "red"], false],
    [["--safe-top", "40px"], false],
    [["--ground", "red"], false],
    [["--border", "red"], false],
    [["--text", "red"], false],
    [["background-image", "none"], false],
    [["--shadow", "none"], false],
    [[5, "red"], false],
    [[null, "red"], false],
    [["--border-radius-md", "8px"], true],
    [["--shadow-hairline", "0 0 0 1px rgba(0, 0, 0, 0.1)"], true],
    [["--font-mono", "ui-monospace, monospace"], true],
  ]);

  // What a browser gives back for a resolved colour (getComputedStyle), and how opaque that is. Anything it cannot
  // read counts as 0, so the bridge never takes it for a colour to write in.
  window.SelfTest.table("resolvedAlpha", [
    [["rgb(20, 20, 19)"], 1],
    [["rgba(20, 20, 19, 0.5)"], 0.5],
    [["rgba(0, 0, 0, 0)"], 0],
    [["rgba(255, 255, 255, 0.87)"], 0.87],
    [["oklch(0.98 0 0)"], 1],
    [["oklch(0.5 0.1 20 / 0.2)"], 0.2],
    [["oklab(0.5 0 0 / none)"], 0],
    [["color(srgb 0.1 0.1 0.1)"], 1],
    [["color(srgb 1 0 0 / 0.5)"], 0.5],
    [["color(display-p3 1 0 0 / 0.25)"], 0.25],
    [["lab(29 39 20 / 1)"], 1],
    [["oklch(0.5 0.1 20 / 1.00000e-7)"], 1e-7],
    [["rgb(0 0 0 / 50%)"], 0.5],
    [["rgb(0 0 0 / 0%)"], 0],
    [["  RGBA(1, 2, 3, 0.75)  "], 0.75],
    [["rgba(1, 2, 3, 7)"], 1], // out of range: held to 0-1
    [["oklch(0.5 0 0 / -1)"], 0],
    // not a shape it knows: 0
    [["rgba(1, 2, 3)"], 0],
    [["rgba(1, 2, 3, x)"], 0],
    [["oklch(0.5 0 0 / )"], 0],
    [["oklch(0.5 0 0 / 0.5 / 0.5)"], 0],
    [["rgb(1, 2, 3"], 0],
    [["color-mix(in srgb, rgb(0, 0, 0), red)"], 0],
    [["canvastext"], 0],
    [["transparent"], 0],
    [[""], 0],
    [[null], 0],
    [[], 0],
    [[0.9], 0],
  ]);

  window.SelfTest.table("dedupe", [
    [[[{ id: "1", text: "same" }, { id: "2", text: "same" }, { id: "1" }, {}, {}, { id: "" }, { id: "" }]],
      [{ id: "1", text: "same" }, { id: "2", text: "same" }, {}, {}, { id: "" }, { id: "" }]]
  ]);
  window.SelfTest.table("token", [[["errors", ["errors"]], "errors"], [["PRIVATE_CUSTOMER", ["errors"]], "(other)"], [[null, []], "(other)"]]);

  /* csv (D7), byte for byte: the BOM, then the header row, then one row per entry, each ending in CRLF. A finite number
     is written as it is; every other cell loses any NUL, is quoted with " doubled, and is prefixed with ' when it starts
     with = + - @, a tab, CR or LF, or their full-width forms, or does past the spaces, controls and invisible marks a
     spreadsheet may drop first. one(cell) is a file with a header "v" and that one cell. */
  var HEAD = "\uFEFF\"v\"\r\n";
  function one(cell, line) { return [[["v"], [[cell]]], HEAD + line + "\r\n"]; }
  window.SelfTest.table("csv", [
    one("=HYPERLINK(\"http://example.com\",\"x\")", "\"'=HYPERLINK(\"\"http://example.com\"\",\"\"x\"\")\""),
    one("+1", "\"'+1\""),
    one("-cmd", "\"'-cmd\""),
    one("@SUM(A1)", "\"'@SUM(A1)\""),
    one("\tTab first", "\"'\tTab first\""),
    one("\rCR first", "\"'\rCR first\""),
    one("\nLF first", "\"'\nLF first\""),
    one("\uFF1D1+1", "\"'\uFF1D1+1\""),
    one("\uFF0B1", "\"'\uFF0B1\""),
    one("\uFF0D1", "\"'\uFF0D1\""),
    one("\uFF20x", "\"'\uFF20x\""),
    one("say \"hi\"", "\"say \"\"hi\"\"\""),
    one("a,b", "\"a,b\""),
    one("two\nlines", "\"two\nlines\""),
    one("two\r\nlines", "\"two\r\nlines\""),
    one(-61, "-61"),
    one("-61", "\"'-61\""),
    one(0, "0"),
    one(4.25, "4.25"),
    one(NaN, "\"NaN\""),
    one(Infinity, "\"Infinity\""),
    one(-Infinity, "\"'-Infinity\""),
    one(null, "\"\""),
    one(undefined, "\"\""),
    one(true, "\"true\""),
    one("", "\"\""),
    // What a spreadsheet may skip before it reads a cell (NUL, which Calc drops; spaces, which its "Trim spaces" drops;
    // other controls; a BOM; zero-width and bidi marks) hides no formula: the cell is prefixed and keeps all it had,
    // but NUL, which a file never holds.
    one(" =1", "\"' =1\""),
    one(" \t =1", "\"' \t' =1\""),
    one("\u0000=1+1", "\"'=1+1\""),
    one("\u0000\u0000-2", "\"'-2\""),
    one("a\u0000b", "\"ab\""),
    one("\u0000", "\"\""),
    one("\u0001@x", "\"'\u0001@x\""),
    one("\u000B+1", "\"'\u000B+1\""),
    one("\u000C=1", "\"'\u000C=1\""),
    one("\u007F=1", "\"'\u007F=1\""),
    one("\u0085=1", "\"'\u0085=1\""),
    one("\u00A0+1", "\"'\u00A0+1\""),
    one("\u3000\uFF1D1", "\"'\u3000\uFF1D1\""),
    one("\uFEFF=1", "\"'\uFEFF=1\""),
    one("\u200B@x", "\"'\u200B@x\""),
    one("\u200D-1", "\"'\u200D-1\""),
    one("\u2060=1", "\"'\u2060=1\""),
    one("\u200E=1", "\"'\u200E=1\""),
    one("\u200F+1", "\"'\u200F+1\""),
    one("\u061C=1", "\"'\u061C=1\""),
    one("\u202E=1", "\"'\u202E=1\""),
    one("\u2066=1", "\"'\u2066=1\""),
    one("\u00AD=1", "\"'\u00AD=1\""),
    one(" \u200B\u0000 \uFF20x", "\"' \u200B \uFF20x\""),
    one(" -61", "\"' -61\""),
    one("   ", "\"   \""),
    one("\u200B", "\"\u200B\""),
    one(" x=1", "\" x=1\""),
    one(" 61", "\" 61\""),
    one("\"=1", "\"\"\"=1\""), // a literal quote first: no formula, only quoted
    one(" \"=1", "\" \"\"=1\""),
    one("a=b", "\"a=b\""),
    one("'=1", "\"'=1\""), // a cell that already starts with ' is not a formula: only quoted
    // A paste splits cells at tabs and rows at line breaks, quotes or not: each part a break starts is checked as a
    // cell of its own, its ' put after the whole run of breaks (a CRLF stays whole).
    one("x\n=1+1\ny", "\"x\n'=1+1\ny\""),
    one("b\r\n@SUM(1,2)\r\nc", "\"b\r\n'@SUM(1,2)\r\nc\""),
    one("a\t=1+1\nb", "\"a\t'=1+1\nb\""),
    one("a\n \u200B+1", "\"a\n' \u200B+1\""),
    one("a\t\n\r-2", "\"a\t\n\r'-2\""),
    one("a\n\uFF1D1", "\"a\n'\uFF1D1\""),
    one("=1\n=2", "\"'=1\n'=2\""),
    one("a\nb=1\n", "\"a\nb=1\n\""),
    one("a\n\"=1\"", "\"a\n\"\"=1\"\"\""),
    [[["=h", "b"], [[1, "x"], [2], "not a row", null]], "\uFEFF\"'=h\",\"b\"\r\n1,\"x\"\r\n2\r\n\r\n\r\n"],
    [[["h"], null], "\uFEFF\"h\"\r\n"],
    [[["h"], []], "\uFEFF\"h\"\r\n"],
  ].concat([
    // Ends of each control or format range, and singletons, at the start and after a pasted line break.
    0x0001, 0x001F, 0x007F, 0x009F, 0x00AD, 0x061C, 0x180E, 0x200B, 0x200F, 0x202A, 0x202E, 0x2060, 0x2064, 0x2066, 0x206F
  ].map(function (code) {
    var part = String.fromCharCode(code) + "=2+2";
    return one(part + "\n" + part, "\"'" + part + "\n'" + part + "\"");
  })));

  /* A file's bytes, written out here by hand (UTF-8, as hex) and not built by csv, so a csv that drops or replaces a
     character outside the BMP, a quote or a line break cannot build the expected text too. The cell is a literal quote
     first, a comma, accented and CJK letters, CRLF and an emoji (U+1F600, a surrogate pair in JS). */
  window.SelfTest.fixture("csv: a file's UTF-8 bytes match an independent fixture", function (pure) {
    var expected = "EF BB BF 22 4E 61 6D 65 22 2C 22 4E 22 0D 0A " + // BOM "Name","N" CRLF
      "22 22 22 5A 6F C3 AB 2C 20 E6 9D B1 E4 BA AC 0D 0A F0 9F 98 80 22 2C 2D 36 31 0D 0A"; // """Zoë, 東京 CRLF 😀",-61 CRLF
    var got = window.SelfTest.csv.hex(pure.csv(["Name", "N"], [["\"Zo\u00EB, \u6771\u4EAC\r\n\uD83D\uDE00", -61]]));
    return got === expected ? [] : ["got " + got];
  });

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
      /* The user's typing in a text box: a marked key, the new value with its input event and, with commit, the
         change event that Enter or leaving the box fires. Under { trusted: true } none of them counts. */
      type: function (node, text, commit) {
        node.dispatchEvent(marked(new frame.contentWindow.KeyboardEvent("keydown", { key: "a", bubbles: true, cancelable: true })));
        node.value = text;
        node.dispatchEvent(marked(new frame.contentWindow.Event("input", { bubbles: true })));
        if (commit) node.dispatchEvent(marked(new frame.contentWindow.Event("change", { bubbles: true })));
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
    fixtures.forEach(function (f) {
      var problems;
      try { problems = f.fn(pure); } catch (e) { problems = ["threw " + e.message]; }
      report("fixture: " + f.name, "-", problems.length === 0 ? "pass" : "fail", problems.join("; "));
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

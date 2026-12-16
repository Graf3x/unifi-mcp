/* The view's side of MCP Apps (io.modelcontextprotocol/ui, 2026-01-26): JSON-RPC over postMessage with the host that
   frames this page. It knows nothing about what the view shows. */

/* How long each request waits for the host's answer, in ms. One that runs out rejects with code "timeout", and its late
   answer is dropped; a download's late answer only frees the next download (D7). */
var TIMEOUTS = {
  "ui/initialize": 15000, "tools/call": 60000, "ui/message": 60000, "ui/update-model-context": 10000,
  "ui/request-display-mode": 10000, "ui/download-file": 600000,
};

/* The longest text a ui/message may carry (Protocol reference); a longer one is refused with code "too-long". */
var MESSAGE_LIMIT = 8000;

/* The hosts verified to serve a method without declaring its capability (D10), as "<hostInfo.name>|<method>": "<date>,
   <surface>" of the spec's "Host handshakes" row that shows it (ViewTests checks the row). Only these get "allowed until
   the first -32601"; every other host, one without hostInfo included, is held to what it declared. No row shows such a
   host yet. */
var COMPAT = {
};

/* What a host may style through its context's styles.variables (D3): custom properties of four families, and in their
   values only these CSS functions. None of them loads anything, so nothing that fetches an image or a font, and no
   legacy script expression, can come in through a style. */
var STYLE_NAME = /^--(color|font|border|shadow)-[a-z0-9-]+$/;
var STYLE_FUNCTIONS = ["light-dark", "rgb", "rgba", "hsl", "hsla", "oklch", "oklab", "color-mix", "calc", "var"];

/* Whether a host's style variable may be put on the page. Pure. The name must be of those families. The value must be a
   string of at most 200 characters that is not blank (a blank custom property would switch off the page's own fallback),
   with nothing that could end the declaration or start another (; { } < > \ @ or a quote), and every "(" in it must
   directly follow one of STYLE_FUNCTIONS: the name is every letter, digit, "-" and "_" before the "(", so a longer or
   an unnamed one does not pass. */
function safeStyleValue(name, value) {
  if (typeof name !== "string" || !STYLE_NAME.test(name)) return false;
  if (typeof value !== "string" || value.length > 200 || !value.trim()) return false;
  if (/[;{}<>\\@"']/.test(value)) return false;
  var calls = value.match(/[A-Za-z0-9_-]*\(/g) || [];
  return calls.every(function (call) { return STYLE_FUNCTIONS.indexOf(call.slice(0, -1).toLowerCase()) >= 0; });
}

/* How opaque a colour is, from the text a browser gives back for it once resolved (getComputedStyle), 0 to 1. Pure.
   Browsers write a resolved colour's alpha last, as "rgba(r, g, b, a)" or after a "/" in every other form, and leave it
   out when it is 1. Text of neither shape, and an alpha that is no number ("none"), count as 0, so a colour this cannot
   read is never taken for a solid one. */
function resolvedAlpha(resolved) {
  if (typeof resolved !== "string") return 0;
  var text = resolved.trim().toLowerCase();
  var written = /^rgba\((?:[^,()/]+,){3}([^,()/]+)\)$/.exec(text) || /^[a-z-]+\([^()/]*\/([^()/]+)\)$/.exec(text);
  if (!written) return /^[a-z-]+\([^()/]+\)$/.test(text) && text.indexOf("rgba(") !== 0 ? 1 : 0;
  var alpha = written[1].trim(), number = /^[0-9.e+-]+%?$/.test(alpha) ? parseFloat(alpha) : NaN;
  if (!isFinite(number)) return 0;
  return Math.min(1, Math.max(0, alpha.slice(-1) === "%" ? number / 100 : number));
}

/* A mount id identifies a peer, including a twin in another tab. Only transcript fields order results. */
function younger(a, b) {
  var at = Date.parse(a.builtAt), bt = Date.parse(b.builtAt);
  if (at !== bt) return at > bt;
  if (a.seq !== b.seq) return a.seq > b.seq;
  return a.tie !== undefined && b.tie !== undefined && a.tie > b.tie;
}

function token(value, known) {
  return typeof value === "string" && Array.isArray(known) && known.indexOf(value) >= 0 ? value : "(other)";
}

/* What makes a spreadsheet take a cell for a formula, or for something other than the text it holds (D7): a leading =,
   +, - or @, their full-width forms ＝ ＋ － ＠ (U+FF1D, U+FF0B, U+FF0D, U+FF20), and a leading tab, CR or LF. */
var FORMULA = /^[=+\-@\t\r\n\uFF1D\uFF0B\uFF0D\uFF20]/;

/* What a spreadsheet may drop from the front of a cell before it reads it, so that a formula behind it would run: white
   space of every kind (Calc's "Trim spaces"; \s takes in the no-break and ideographic spaces and the BOM), the C0 and
   C1 controls and DEL (Calc drops NUL), the soft hyphen, and the zero-width and bidi marks (U+061C, U+180E,
   U+200B-U+200F, U+202A-U+202E, U+2060-U+2064, U+2066-U+206F). */
var IGNORABLE = /^[\s\u0000-\u001F\u007F-\u009F\u00AD\u061C\u180E\u200B-\u200F\u202A-\u202E\u2060-\u2064\u2066-\u206F]+/;

/* A CSV file of these rows under these headers (D7). Pure. A spreadsheet never evaluates a cell as a formula, and
   numbers stay numbers:
   - a finite number is written as it is, so -61 stays a number;
   - every other cell is its text (null and undefined are empty) without NUL, which a spreadsheet drops and a file
     should not hold; with a ' before it when it starts as FORMULA says, or would once what IGNORABLE matches is taken
     off its front, so the string "-61", "=1+1" and " =1+1" stay text (the cell keeps the characters looked past);
     with a ' also after each run of tabs and line breaks inside it whose next part starts that way, since a paste
     splits cells at tabs and rows at line breaks (and quotes do not hold a pasted line together), so "x\n=1+1" is
     written x, a line break, '=1+1; and always in quotes, with each " in it doubled, so a comma, a quote or a line
     break stays inside the cell when the file is opened.
   The file starts with a byte order mark, so names in any script read right, and every row ends with CRLF. */
function csv(headers, rows) {
  function cell(value) {
    if (typeof value === "number" && isFinite(value)) return String(value);
    var text = String(value === null || value === undefined ? "" : value).replace(/\u0000/g, "");
    function starts(part) { return FORMULA.test(part) || FORMULA.test(part.replace(IGNORABLE, "")); }
    var safe = text.replace(/([\t\r\n]+)([^\t\r\n]*)/g, function (all, breaks, part) {
      return breaks + (starts(part) ? "'" : "") + part;
    });
    return "\"" + (starts(text) ? "'" : "") + safe.replace(/"/g, "\"\"") + "\"";
  }
  function line(row) {
    return (Array.isArray(row) ? row : []).map(cell).join(",") + "\r\n";
  }
  return "\uFEFF" + [headers].concat(Array.isArray(rows) ? rows : []).map(line).join("");
}

/* A page's one live region (region, role="status"), shown beside the control that caused its sentence rather than at the
   end of the page, where a long page leaves it out of sight. say(text, near) writes text to the region, so a screen
   reader reads it out once, and shows it on screen just after near: an element, a CSS selector, or a function that
   returns an element. A selector or a function is looked up again after every change to the page, so the sentence
   follows a control the page draws anew. While it shows there, the region is kept out of sight (still read) and the
   copy beside the control is hidden from assistive technology: the sentence is shown once and read once. show(near)
   does the same for what the region already holds, for a page that writes its region itself. The sentence goes back
   to the region's own place when near is not given or finds nothing on the page, and as soon as anything else writes
   to the region (a write of the same content keeps it beside near). say("") empties the region. */
function statusBeside(region) {
  var HIDDEN = ";position:absolute;width:1px;height:1px;margin:-1px;padding:0;border:0;overflow:hidden;clip-path:inset(50%);white-space:nowrap";
  var echo = document.createElement("span"), near = null, said = null, saved = null, watch = null;
  echo.className = "beside";
  echo.setAttribute("aria-hidden", "true");
  function anchor() {
    var node = typeof near === "function" ? near() : typeof near === "string" ? document.querySelector(near) : near;
    return node && node.nodeType === 1 && node.isConnected && !region.contains(node) && !node.contains(region) ? node : null;
  }
  function drop() {
    if (watch) watch.disconnect();
    watch = near = said = null;
    echo.remove();
    if (saved !== null) region.style.cssText = saved;
    saved = null;
  }
  /* What the region holds, as far as a reader or the eye can tell: its text and its tone. */
  function held() { return region.className + "|" + region.textContent; }
  function place() {
    if (near === null) return;
    var at = held() === said ? anchor() : null;
    if (!at) return drop();
    if (echo.previousSibling !== at) at.after(echo);
    echo.style.marginInlineStart = /flex|grid/.test(getComputedStyle(at.parentNode).display) ? "" : ".5em";
  }
  function show(where) {
    drop();
    if (!where || !region.textContent.trim()) return;
    near = where;
    if (!anchor()) { near = null; return; }
    said = held();
    echo.replaceChildren.apply(echo, Array.prototype.map.call(region.childNodes, function (node) { return node.cloneNode(true); }));
    echo.style.color = getComputedStyle(region).color;
    echo.style.overflowWrap = "anywhere";
    saved = region.style.cssText;
    region.style.cssText = saved + HIDDEN;
    place();
    /* A control at the bottom edge leaves the sentence just past it: bring it into sight, scrolling only that far. */
    if (echo.isConnected) echo.scrollIntoView({ block: "nearest", inline: "nearest" });
    watch = new MutationObserver(place);
    watch.observe(document.body, { childList: true, characterData: true, subtree: true });
  }
  return {
    say: function (text, where) { region.textContent = text || ""; show(where); },
    show: show,
  };
}

/* Says in a page's live region (region) that "Open full view" did not open it. The host's own control may open it all the
   same, before the host's answer comes or after, and then the sentence is not true: none is written while the view is
   full screen, and one already there goes when the view gets there. Anything else the region says stays. Called once,
   when the page starts; the function it returns takes the sentence. */
function fullViewRefusal(app, region) {
  var said = null;
  function full(context) { return !!context && context.displayMode === "fullscreen"; }
  app.onContext(function (context) {
    if (said === null || !full(context)) return;
    if (region.textContent === said) region.textContent = "";
    said = null;
  });
  return function (text) { if (!full(app.context())) region.textContent = said = text; };
}

/* What the user does to copy the text in a page's box themselves (D7), where the page could not. selected: all of it is
   still selected. For a finger, on a device the host says is touched and cannot hover (its context's
   deviceCapabilities) or whose main pointer is coarse, there is no Ctrl key to speak of; a laptop that also has a touch
   screen keeps the keyboard's words. */
function copyHint(context, selected) {
  var can = context && context.deviceCapabilities;
  var finger = !!can && can.touch === true && can.hover !== true || window.matchMedia("(pointer: coarse)").matches;
  return finger ? selected ? "Touch and hold the selected text, then choose Copy." : "Touch and hold the text in the box, choose Select all, then Copy."
    : selected ? "Press Ctrl+C (or Cmd+C) to copy." : "Click in the box, press Ctrl+A, then Ctrl+C (Cmd on a Mac).";
}

/* Where a sentence about a question to Claude goes (statusBeside's near): after the last of the buttons that stand
   together with the one of this key, found again after each redraw of root. */
function besideKey(root, key) {
  return function () {
    var button = Array.from(root.querySelectorAll("button")).find(function (b) { return b.dataset.key === key; });
    return button ? button.parentNode.querySelector(":scope > button:last-of-type") : null;
  };
}

/* The height a table's header takes over the rows: its own where the head or its cells are sticky, none where the page
   lets it scroll by (a narrow layout). */
function pinnedHeight(head) {
  var cell = head.querySelector("th");
  return [head, cell].some(function (n) { return n && getComputedStyle(n).position === "sticky"; }) ? head.getBoundingClientRect().height : 0;
}

/* Keeps the focus out from under a table's sticky header. A browser that scrolls a focused control into sight (Shift+Tab
   up the rows) stops it at the top edge of what scrolls, where the header lies over it, so both things that may scroll,
   the tables' own box and the document, are padded there by the tallest header's height. The page calls the function
   this returns after each redraw of the box; a header that changes height in between (its buttons wrap in a narrower
   frame, or grow for a finger) is followed. */
function roomUnderHeaders(box) {
  function measure() {
    var tallest = 0;
    box.querySelectorAll("thead").forEach(function (head) { tallest = Math.max(tallest, pinnedHeight(head)); });
    box.style.scrollPaddingTop = document.documentElement.style.scrollPaddingTop = Math.ceil(tallest) + "px";
  }
  var watch = window.ResizeObserver ? new ResizeObserver(measure) : null;
  return function () {
    if (watch) {
      watch.disconnect();
      box.querySelectorAll("thead").forEach(function (head) { watch.observe(head); });
    }
    measure();
  };
}

/* A view's heading, which can hold the focus without being a stop for Tab. "Open full view" is gone once the view is full
   screen, and the focus it had would drop to the page as a whole: the view moves it here, where a screen reader names
   the view and the next Tab goes to its first control. Not to a filter box, which would open a phone's keyboard. Its key
   ("title") lets a redraw find it again, as any control. */
function heading(text) {
  var node = document.createElement("h1");
  node.textContent = text;
  node.tabIndex = -1;
  node.dataset.key = "title";
  return node;
}

/* Keep the first occurrence of each supplied identity. Rows without one can legitimately be identical. */
function dedupe(rows) {
  var seen = new Set();
  return rows.filter(function (row) {
    if (typeof row.id !== "string" || !row.id) return true;
    if (seen.has(row.id)) return false;
    seen.add(row.id);
    return true;
  });
}

function createApp(info, options) {
  "use strict";
  var nextId = 1, pending = new Map(), context = null, lastHeight = -1, observer = null;
  var root = document.documentElement;
  var handlers = { result: [], input: [], context: [], cancelled: [], teardown: [], failed: [], superseded: [] };
  /* "connecting", then "ready" or "failed"; "closed" once the host tore the view down. Before "ready" only the answer
     to ui/initialize is taken; once "failed" or "closed", nothing more comes in or goes out. The initialize result is
     kept as the host gave it. */
  var phase = "connecting", initialized = null;
  /* Methods the host answered -32601 ("Method not found"): off for the rest of the page's life, on any host. */
  var off = {};
  /* The backstop for the user-action rule: nothing reaches the model before the user has pressed, typed or clicked.
     Only the user's own input counts (own, below), never an event a script made. A click counts on its own: an
     assistive technology's default action or voice control may fire one with no press or key before it. The rule
     itself is the page's: it calls sendMessage and updateContext only from its own click and key handlers. */
  var acted = false;
  var GESTURES = ["pointerdown", "keydown", "click"];
  /* The display modes the page says it can be shown in (options.displayModes), which the handshake declares as they
     are. A page that names none declares none, and may ask for none. */
  var modes = options && Array.isArray(options.displayModes) ? options.displayModes.slice() : null;

  function has(object, key) { return Object.prototype.hasOwnProperty.call(object, key); }
  function isObject(value) { return value !== null && typeof value === "object" && !Array.isArray(value); }
  /* An id the host may give a request: a string or an integer. */
  function validId(id) { return typeof id === "string" || Number.isInteger(id); }
  function post(message) { window.parent.postMessage(message, "*"); }
  function notify(method, params) { post({ jsonrpc: "2.0", method: method, params: params }); }
  function answer(id, result) { post({ jsonrpc: "2.0", id: id, result: result }); }
  function refuse(id, code, message) { post({ jsonrpc: "2.0", id: id, error: { code: code, message: message } }); }
  function failure(code, message) { var error = new Error(message); error.code = code; return error; }
  /* lock, when given, is told the request's id: a download's lock, which its late answer frees (downloadFile). */
  function request(method, params, lock) {
    return new Promise(function (resolve, reject) {
      var id = nextId++;
      if (lock) lock.id = id;
      var timer = has(TIMEOUTS, method) ? setTimeout(function () {
        if (!pending.has(id)) return;
        pending.delete(id);
        reject(failure("timeout", "The host did not answer " + method + " in time."));
      }, TIMEOUTS[method]) : null;
      pending.set(id, { method: method, resolve: resolve, reject: reject, timer: timer });
      post({ jsonrpc: "2.0", id: id, method: method, params: params });
    });
  }
  /* The host's answer to one of ours, matched by its exact id (a Map: "1" is not 1). An answer is a result, or an error
     with an integer code and a string message, never both; anything else is no answer and is dropped, and the
     request's timeout still runs. A JSON-RPC error keeps its numeric code. An answer to a request that is no longer
     waiting (never asked, or timed out) is dropped too, except that the late answer to a download frees the lock it
     still holds (D7): nothing else comes of it, a -32601 included. */
  function settle(message) {
    var hasResult = message.result !== undefined, hasError = message.error !== undefined;
    if (hasResult === hasError) return;
    if (hasError && !(isObject(message.error) && Number.isInteger(message.error.code) && typeof message.error.message === "string")) return;
    var waiting = pending.get(message.id);
    if (!waiting) {
      if (download && download.id === message.id) free(download);
      return;
    }
    pending.delete(message.id);
    clearTimeout(waiting.timer);
    if (hasResult) return waiting.resolve(message.result);
    if (message.error.code === -32601) off[waiting.method] = true;
    waiting.reject(failure(message.error.code, message.error.message));
  }
  /* One download at a time (D7). The lock is held from the request until the host answers it, even once the request has
     timed out: the host's save dialog may still be open then, and a second request would race it. Only the host's
     answer, in time or late, frees it. */
  var download = null;
  function free(lock) {
    if (download !== lock) return;
    download = null;
    lock.release();
  }
  function emit(kind, value) { handlers[kind].slice().forEach(function (fn) { fn(value); }); }

  /* Only a stamped result delivered by the host can join this mount to the channel. Keep peers' current subjects so
     moving between screens can update the gates immediately, before the click handler sends its context. */
  var channel = null, key = null, subject = null, peers = new Map(), superseded = false, electionClosed = false;
  function validStamp(value) {
    if (!isObject(value) || typeof value.builtAt !== "string" || value.builtAt.length !== 24 ||
        !/^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}Z$/.test(value.builtAt) || !Number.isSafeInteger(value.seq) || value.seq < 1) return false;
    var ms = Date.parse(value.builtAt);
    return Number.isFinite(ms) && new Date(ms).toISOString() === value.builtAt;
  }
  function validSubject(value) {
    return typeof value === "string" && value.length > 0 && value.length <= 200 && !/[^a-z0-9:|_-]/i.test(value);
  }
  function recompute() {
    var older = false;
    peers.forEach(function (peer) { if (peer.subject === subject && younger(peer, key)) older = true; });
    if (older === superseded) return;
    superseded = older;
    emit("superseded", older);
  }
  function announce(type) {
    if (channel && subject) channel.postMessage(Object.assign({ type: type, subject: subject }, key));
  }
  function receivePeer(event) {
    var peer = event.data;
    if (!isObject(peer) || typeof peer.instance !== "string" || peer.instance.length !== 16 ||
        !/^[a-f0-9]{16}$/.test(peer.instance) || peer.instance === key.instance) return;
    if (peer.type === "bye" && Object.keys(peer).length === 2) peers.delete(peer.instance);
    else {
      if ((peer.type !== "hello" && peer.type !== "born") || !validStamp(peer) || !validSubject(peer.subject) ||
          (has(peer, "tie") && (typeof peer.tie !== "string" || peer.tie.length > 128)) ||
          Object.keys(peer).length !== (has(peer, "tie") ? 6 : 5)) return;
      peers.set(peer.instance, peer);
      if (peer.type === "hello") announce("born");
    }
    recompute();
  }
  function mountKey(result) {
    if (key || electionClosed || !options || !options.channel) return;
    var model = isObject(result._meta) && result._meta[options.metaKey];
    if (!validStamp(model)) return;
    try {
      var bytes = crypto.getRandomValues(new Uint8Array(8));
      var instance = Array.from(bytes, function (byte) { return byte.toString(16).padStart(2, "0"); }).join("");
      key = { instance: instance, builtAt: model.builtAt, seq: model.seq };
      var id = context && context.toolInfo && context.toolInfo.id;
      if (validId(id) && String(id).length <= 128) key.tie = String(id);
      openChannel();
    } catch (e) { leaveElection(); } // the host may disable channels in its sandbox
  }
  function openChannel() {
    channel = new BroadcastChannel(options.channel);
    channel.onmessage = receivePeer;
  }
  function elect(next) {
    if (!channel) return;
    next = validSubject(next) ? next : null;
    if (next === subject) return;
    if (!next && channel && subject) channel.postMessage({ type: "bye", instance: key.instance });
    subject = next;
    announce("hello");
    recompute();
  }
  function closeChannel() {
    if (channel) {
      if (subject) channel.postMessage({ type: "bye", instance: key.instance });
      channel.close();
      channel = null;
    }
    peers.clear();
    recompute();
  }
  function leaveElection() {
    electionClosed = true;
    window.removeEventListener("pagehide", pageHide);
    window.removeEventListener("pageshow", pageShow);
    closeChannel();
    subject = null;
  }
  function pageHide(event) {
    if (event.persisted) closeChannel();
    else leaveElection();
  }
  function pageShow(event) {
    if (!event.persisted || phase !== "ready" || !key || channel || electionClosed) return;
    try {
      openChannel();
      announce("hello");
    } catch (e) { leaveElection(); }
  }
  window.addEventListener("pagehide", pageHide);
  window.addEventListener("pageshow", pageShow);

  /* The theme: the host's, else the system's. data-theme and the colour scheme go on <html> together, so the host's
     light-dark() colours resolve for the theme the page shows. */
  var systemLight = window.matchMedia ? window.matchMedia("(prefers-color-scheme: light)") : null;
  function applyTheme() {
    var asked = context && context.theme;
    var theme = asked === "light" || asked === "dark" ? asked : systemLight && systemLight.matches ? "light" : "dark";
    root.setAttribute("data-theme", theme);
    root.style.colorScheme = theme;
  }

  /* A colour the page can stand on: one the browser can use as it is. Not one with a variable in it (a variable may
     resolve to nothing, or to something that is no colour), and not a word that names no colour of its own: the
     CSS-wide keywords, which a browser takes for any property, and currentcolor, which is whatever the text already
     is. */
  var NO_COLOUR = ["inherit", "initial", "unset", "revert", "revert-layer"];
  function usableColour(value) {
    var text = value.trim().toLowerCase();
    if (text.indexOf("var(") >= 0 || text.indexOf("currentcolor") >= 0 || NO_COLOUR.indexOf(text) >= 0) return false;
    return !!(window.CSS && CSS.supports && CSS.supports("color", value));
  }
  /* A colour text can be written in: a usable colour that is at least half opaque as the browser resolves it for the
     theme shown (light-dark() picks its side there), so "transparent" and a colour with next to no alpha never count.
     It is resolved on a probe that is on the page only while it is read. */
  var HALF = 0.5;
  function usableInk(value) {
    if (!usableColour(value)) return false;
    var probe = document.createElement("span");
    probe.style.color = value;
    root.appendChild(probe);
    var resolved = getComputedStyle(probe).color;
    root.removeChild(probe);
    return resolvedAlpha(resolved) >= HALF;
  }
  /* The host's style variables, on <html>. Everything put there before is removed first, so a variable the host
     withdrew or changed to something refused is gone; then each one that passes the filter is written. The host's
     stylesheet text for fonts is never read: it would load them.
     data-host-colours="1" tells the page it may drop its own ground and stand on the host's: set only when the host's
     ground passed and is a usable colour, its text passed and is a colour text can be written in, and its secondary
     text, when it gives one, is such a colour too. So the page never ends up see-through under a text colour that was
     not checked, nor with its lesser text (a timestamp, a port's state) invisible. A value that passes the filter but
     is no colour is still written as a variable; it just never earns the mark. */
  var styled = [];
  function applyHostStyles(variables) {
    styled.forEach(function (name) { root.style.removeProperty(name); });
    styled = [];
    var given = isObject(variables) ? variables : {};
    Object.keys(given).forEach(function (name) {
      if (!safeStyleValue(name, given[name])) return;
      root.style.setProperty(name, given[name]);
      styled.push(name);
    });
    function gave(name) { return styled.indexOf(name) >= 0; }
    function ink(name) { return gave(name) && usableInk(given[name]); }
    var ground = gave("--color-background-primary") && usableColour(given["--color-background-primary"]);
    if (ground && ink("--color-text-primary") && (!gave("--color-text-secondary") || ink("--color-text-secondary"))) root.dataset.hostColours = "1";
    else delete root.dataset.hostColours;
  }
  /* The theme and the styles together: the mark depends on the theme (a light-dark() colour is checked for the side
     that shows), so it is worked out again whenever the theme may have changed, the system's included. */
  function restyle() {
    applyTheme();
    applyHostStyles(context && isObject(context.styles) ? context.styles.variables : null);
  }
  if (systemLight && systemLight.addEventListener) systemLight.addEventListener("change", restyle);
  applyTheme();
  /* Whether the user touches the screen, as the host says (deviceCapabilities.touch): data-touch="1" on <html>, for the
     page's finger-sized targets. Only true counts; anything else, or a host that says nothing, takes the mark away. */
  function applyTouch(capabilities) {
    if (isObject(capabilities) && capabilities.touch === true) root.dataset.touch = "1";
    else delete root.dataset.touch;
  }
  /* The host's safe area, as --safe-top, -right, -bottom and -left on <html>, in px: each side a finite number, kept
     between 0 and 100. A side the host withdrew, or gave as anything else, is 0 again (the property goes). */
  function applyInsets(insets) {
    ["top", "right", "bottom", "left"].forEach(function (side) {
      var px = isObject(insets) && typeof insets[side] === "number" && isFinite(insets[side]) ? Math.min(100, Math.max(0, insets[side])) : 0;
      if (px > 0) root.style.setProperty("--safe-" + side, px + "px");
      else root.style.removeProperty("--safe-" + side);
    });
  }

  /* Where the host shows the view, and what it says of the view's height (D12), on <html> for the page's layout.
     data-display: "fullscreen" when the context's displayMode says so (a host's side panel says the same), else
     "inline". Full screen, the two ways a host states a height are kept apart:
     - a fixed one (containerDimensions.height, a number above 0) is data-fill="1": the page is to be exactly as tall
       as its frame, and scroll inside itself;
     - a cap (containerDimensions.maxHeight, when no height is fixed) is data-fill="most", with the cap in px as
       --most-height: the page is as tall as its content up to the cap, and only then scrolls inside itself.
     With neither, and always in the conversation, there is no data-fill: the page is as tall as its content and the
     host is told that height. (What a cap means in the conversation is the page's own business: it has no scroll of
     its own there.) */
  function applyDisplay() {
    var full = context.displayMode === "fullscreen", box = isObject(context.containerDimensions) ? context.containerDimensions : {};
    function stated(px) { return typeof px === "number" && isFinite(px) && px > 0; }
    root.dataset.display = full ? "fullscreen" : "inline";
    root.style.removeProperty("--most-height");
    if (full && stated(box.height)) root.dataset.fill = "1";
    else if (full && stated(box.maxHeight)) {
      root.dataset.fill = "most";
      root.style.setProperty("--most-height", box.maxHeight + "px");
    }
    else delete root.dataset.fill;
  }

  /* Whether the browser can write a time in this locale, or in this time zone (D13). */
  function writes(key, value) {
    if (typeof value !== "string" || !value) return false;
    try { new Intl.DateTimeFormat(key === "locale" ? value : undefined, key === "timeZone" ? { timeZone: value } : {}); } catch (e) { return false; }
    return true;
  }
  function merge(over) {
    var merged = {};
    [context, over].forEach(function (part) { Object.keys(part || {}).forEach(function (key) { merged[key] = part[key]; }); });
    // One the browser cannot use is left out, on its own, so that the pages write in the other and not in neither.
    ["locale", "timeZone"].forEach(function (key) { if (!writes(key, merged[key])) delete merged[key]; });
    context = merged;
    restyle();
    applyInsets(context.safeAreaInsets);
    applyTouch(context.deviceCapabilities);
    var previousMode = root.dataset.display;
    applyDisplay();
    var moved = previousMode && previousMode !== root.dataset.display;
    if (moved) lastHeight = -1;
    emit("context", context);
    if (moved) reportSize(); // even a round trip within one ResizeObserver frame needs the inline height again
  }
  /* Height only. The page fills whatever width it is given, and a host applies a width it is told: one measured
     while a scrollbar is showing would narrow the frame a little more each time the page grows. The height is the
     body's with its padding, so the observer watches that box (the border box): a safe area that changes only the
     padding still changes the height the host must give. */
  function reportSize() {
    var height = document.body.offsetHeight;
    if (height === lastHeight) return;
    lastHeight = height;
    notify("ui/notifications/size-changed", { height: height });
  }

  /* Teardown: the bridge closes first (nothing more in or out; no timer, observer or listener left), then every page
     handler runs in order, each whether or not one before it threw. Only then the answer: {} when all of them
     finished, else an internal error. */
  function teardown(id) {
    phase = "closed";
    leaveElection();
    window.removeEventListener("message", receive);
    GESTURES.forEach(function (type) { window.removeEventListener(type, act, true); });
    if (systemLight && systemLight.removeEventListener) systemLight.removeEventListener("change", restyle);
    if (observer) observer.disconnect();
    pending.forEach(function (waiting) { clearTimeout(waiting.timer); });
    pending.clear();
    var failed = false;
    handlers.teardown.slice().forEach(function (fn) { try { fn({}); } catch (e) { failed = true; } });
    if (failed) refuse(id, -32603, "Internal error");
    else answer(id, {});
  }

  /* A request from the host: ping and teardown, with params absent or an object; "Method not found" for anything else. */
  function hostRequest(message) {
    if (message.method !== "ping" && message.method !== "ui/resource-teardown") return refuse(message.id, -32601, "Method not found");
    if (message.params !== undefined && !isObject(message.params)) return refuse(message.id, -32602, "Invalid params");
    if (message.method === "ping") return answer(message.id, {});
    teardown(message.id);
  }

  /* A notification from the host. One whose params are not an object or do not fit is ignored, as is one the bridge does
     not know. */
  function hostNotification(message) {
    if (message.params !== undefined && !isObject(message.params)) return;
    var params = message.params || {};
    if (message.method === "ui/notifications/tool-result") {
      mountKey(params);
      emit("result", params);
    }
    else if (message.method === "ui/notifications/tool-input") emit("input", isObject(params.arguments) ? params.arguments : {});
    else if (message.method === "ui/notifications/tool-cancelled") {
      if (params.reason !== undefined && typeof params.reason !== "string") return;
      leaveElection();
      emit("cancelled", { reason: params.reason ? params.reason.slice(0, 200) : "" });
    }
    else if (message.method === "ui/notifications/host-context-changed") merge(params);
  }

  function receive(event) {
    if (event.source !== window.parent) return;
    var message = event.data;
    if (!isObject(message) || message.jsonrpc !== "2.0") return;
    if (phase === "connecting") {
      // Before the handshake is done only its answer counts: no ping, no notification, no other answer.
      if (!has(message, "method") && message.id === initializeId) settle(message);
      return;
    }
    if (phase !== "ready") return; // failed: the page said it could not connect, and stays that way
    if (!has(message, "method")) return settle(message);
    // A method that is not a string, or an id that is neither a string nor an integer (null included), makes no
    // request: "Invalid Request", and nothing else happens. A message with no id at all is a notification.
    var hasId = has(message, "id");
    if (typeof message.method !== "string" || (hasId && !validId(message.id))) {
      if (hasId) refuse(validId(message.id) ? message.id : null, -32600, "Invalid Request");
      return;
    }
    if (hasId) hostRequest(message);
    else hostNotification(message);
  }
  window.addEventListener("message", receive);

  /* Whether an event is the user's own input (isTrusted): a press, a key or a click the browser made, never one a
     script made, whatever the user did before it. */
  function own(event) { return isObject(event) && event.isTrusted === true; }
  function act(event) { if (own(event)) acted = true; }
  GESTURES.forEach(function (type) { window.addEventListener(type, act, true); });

  /* A refused, unanswered or malformed handshake fails the page: it says so (onFailed) and sends nothing more. */
  var initializeId = nextId;
  var ready = request("ui/initialize", { protocolVersion: "2026-01-26", appInfo: info, appCapabilities: modes ? { availableDisplayModes: modes } : {} }).then(function (result) {
    if (!isObject(result)) throw failure("invalid", "The host's answer to ui/initialize is not an object.");
    return result;
  }).then(function (result) {
    initialized = result;
    phase = "ready";
    notify("ui/notifications/initialized");
    merge(isObject(initialized.hostContext) ? initialized.hostContext : null);
    if (window.ResizeObserver) { observer = new ResizeObserver(reportSize); observer.observe(document.body, { box: "border-box" }); }
    reportSize();
    return initialized;
  }, function (error) {
    phase = "failed";
    emit("failed", error);
    throw error;
  });
  ready.catch(function () {});

  /* What the host declared at the handshake ([T] McpUiHostCapabilities), method by method. Each marker is an object
     ({} at least); false, true, null or anything else is read as absent. */
  function capabilities() {
    var c = initialized && initialized.hostCapabilities;
    return isObject(c) ? c : {};
  }
  function declared(method) {
    var c = capabilities();
    if (method === "tools/call") return isObject(c.serverTools);
    if (method === "ui/message") return isObject(c.message) && isObject(c.message.text);
    if (method === "ui/update-model-context") return isObject(c.updateModelContext) && isObject(c.updateModelContext.text);
    return false;
  }
  function allowed(method) {
    if (phase !== "ready" || off[method]) return false;
    if (declared(method)) return true;
    var host = initialized.hostInfo;
    return isObject(host) && typeof host.name === "string" && has(COMPAT, host.name + "|" + method);
  }
  /* Whether the view may ask the host to show it in this display mode: the page declared the mode, and the host's
     context lists it now (hostContext.availableDisplayModes, which a host may change while the view runs). No host is
     let off this one: COMPAT does not cover it. */
  function canDisplay(mode) {
    if (phase !== "ready" || off["ui/request-display-mode"] || !modes || modes.indexOf(mode) < 0) return false;
    var offered = context && context.availableDisplayModes;
    return Array.isArray(offered) && offered.indexOf(mode) >= 0;
  }
  /* Whether to draw a control that saves a file: the host declared downloads ([T] hostCapabilities.downloadFile, an
     object) and has not answered the method -32601 since. No host is let off this one: COMPAT does not cover it. */
  function canDownload() { return phase === "ready" && !off["ui/download-file"] && isObject(capabilities().downloadFile); }
  /* Why a request that acts for the user (it reaches the model, moves the view, or hands the user a file) may not go, or
     null when it may: never from a copy a newer one superseded, and never before the user has acted. Every request of
     that kind goes through here, whatever its capability.
     downloadFile (ui/download-file, which hands the user a file) goes through here too, before its capability is
     asked: refusal() below asks this only for what reaches the model, so a download gated by refusal(method, false)
     alone would go from a superseded copy (D2, D7). */
  function untimely() {
    if (superseded) return failure("superseded", "Another copy is active.");
    if (!acted) return failure("no-gesture", "Nothing reaches the model, and nothing moves the view, before the user acts.");
    return null;
  }
  function unsupported(method) { return failure("unsupported", "The host does not offer " + method + "."); }
  /* Why a host-bound request may not go, or null when it may. */
  function refusal(method, toModel) {
    return (toModel ? untimely() : null) || (allowed(method) ? null : unsupported(method));
  }

  return {
    ready: ready,
    isUserEvent: own,
    elect: elect,
    onSuperseded: function (fn) { handlers.superseded.push(fn); fn(superseded); },
    onResult: function (fn) { handlers.result.push(fn); },
    onInput: function (fn) { handlers.input.push(fn); },
    onContext: function (fn) { handlers.context.push(fn); if (context) fn(context); },
    /* fn({ reason }): reason is the host's text, at most 200 characters, or "". */
    onCancelled: function (fn) { handlers.cancelled.push(fn); },
    onTeardown: function (fn) { handlers.teardown.push(fn); },
    onFailed: function (fn) { handlers.failed.push(fn); if (phase === "failed") fn(); },
    hostCapabilities: function () { return initialized ? initialized.hostCapabilities : undefined; },
    hostInfo: function () { return initialized ? initialized.hostInfo : undefined; },
    context: function () { return context; },
    /* Whether to draw controls that call tools, or that ask Claude. */
    canCallTools: function () { return allowed("tools/call"); },
    canMessage: function () { return allowed("ui/message"); },
    /* Whether to draw a control that asks for this display mode. */
    canDisplay: canDisplay,
    /* Whether to draw a control that saves a file; where there is none, the page offers the text to copy instead. */
    canDownload: canDownload,
    callTool: function (name, args) {
      var refused = refusal("tools/call", false);
      return refused ? Promise.reject(refused) : request("tools/call", { name: name, arguments: args });
    },
    sendMessage: function (text) {
      var refused = refusal("ui/message", true) ||
        (String(text).length > MESSAGE_LIMIT ? failure("too-long", "A message may carry at most " + MESSAGE_LIMIT + " characters.") : null);
      return refused ? Promise.reject(refused) : request("ui/message", { role: "user", content: [{ type: "text", text: text }] });
    },
    /* Best effort: never rejects. Resolves { sent: true } once the host took it, else { sent: false, code }. */
    updateContext: function (text) {
      var refused = refusal("ui/update-model-context", true);
      if (refused) return Promise.resolve({ sent: false, code: refused.code });
      return request("ui/update-model-context", { content: [{ type: "text", text: text }] })
        .then(function () { return { sent: true }; }, function (error) { return { sent: false, code: error.code }; });
    },
    /* Asks the host to show the view in another display mode. Resolves with the host's { mode }: the mode the view is
       in afterwards, which is not the one asked for when the host refused. The view's layout follows the host's
       context (onContext), which the host changes when it moves the view, not this answer.
       A host takes the request only straight from the user's press or key (Claude wants a recent one, and focus in the
       view). So the page calls this in its click handler, before anything asynchronous, and the request is posted
       before this returns: nothing here waits. event is the click being handled, and it must be the user's own: a
       press somewhere else earlier does not let a script's click move the view. */
    requestDisplayMode: function (mode, event) {
      var refused = untimely() || (own(event) ? null : failure("no-gesture", "Only the user's own click or key moves the view.")) ||
        (canDisplay(mode) ? null : unsupported("ui/request-display-mode"));
      if (refused) return Promise.reject(refused);
      return request("ui/request-display-mode", { mode: mode }).then(function (result) {
        if (!isObject(result) || typeof result.mode !== "string") throw failure("invalid", "The host's answer to ui/request-display-mode names no mode.");
        return { mode: result.mode };
      });
    },
    /* Hands the user a file (ui/download-file): name is the file's name, letters, digits, ".", "_" and "-" ending in
       .csv, and text the CSV (D7). Only from the user's own action and never from a superseded copy (untimely(), asked
       first), one at a time (code "busy"), only where the host offers downloads, and with a name of that shape (code
       "invalid"). The host asks the user before it saves anything.
       Resolves { ok } once the host answered: ok is false when the host says the download did not finish (isError:
       refused, cancelled or failed; it does not say which). A JSON-RPC error rejects with its numeric code, and -32601
       also turns downloads off (canDownload). A request the host does not answer in time rejects with code "timeout";
       the host's dialog may still be open, so the lock stays, and the error's released resolves once the host's late
       answer frees it. Until then every download is "busy". */
    downloadFile: function (name, text) {
      var refused = untimely() || (download ? failure("busy", "A download is still waiting for the host's answer.") : null) ||
        (canDownload() ? null : unsupported("ui/download-file")) ||
        (typeof name === "string" && /^[A-Za-z0-9_-][A-Za-z0-9_.-]{0,95}\.csv$/.test(name) && typeof text === "string" ? null
          : failure("invalid", "A download needs a plain .csv file name and the text of the file."));
      if (refused) return Promise.reject(refused);
      var lock = { id: null };
      lock.released = new Promise(function (resolve) { lock.release = resolve; });
      download = lock;
      return request("ui/download-file", { contents: [{ type: "resource", resource: { uri: "file:///" + name, mimeType: "text/csv", text: text } }] }, lock)
        .then(function (result) {
          free(lock);
          return { ok: isObject(result) && !result.isError };
        }, function (error) {
          if (error.code === "timeout") error.released = lock.released;
          else free(lock);
          throw error;
        });
    },
  };
}
/* DOM-free helpers, open to the development host's table cases; later phases add to it. */
createApp.pure = { safeStyleValue: safeStyleValue, resolvedAlpha: resolvedAlpha, younger: younger, token: token, dedupe: dedupe, csv: csv };

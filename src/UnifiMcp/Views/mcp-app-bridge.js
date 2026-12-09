/* The view's side of MCP Apps (io.modelcontextprotocol/ui, 2026-01-26): JSON-RPC over postMessage with the host that
   frames this page. It knows nothing about what the view shows. */

/* How long each request waits for the host's answer, in ms. One that runs out rejects with code "timeout", and its late
   answer is dropped. */
var TIMEOUTS = {
  "ui/initialize": 15000, "tools/call": 60000, "ui/message": 60000, "ui/update-model-context": 10000,
  "ui/request-display-mode": 10000, "ui/download-file": 600000,
};

/* The hosts verified to serve a method without declaring its capability (D10), as "<hostInfo.name>|<method>": "<date>,
   <surface>" of the spec's "Host handshakes" row that shows it (ViewTests checks the row). Only these get "allowed until
   the first -32601"; every other host, one without hostInfo included, is held to what it declared. No row shows such a
   host yet. */
var COMPAT = {
};

function createApp(info) {
  "use strict";
  var nextId = 1, pending = {}, context = null, lastHeight = -1;
  var handlers = { result: [], input: [], context: [], cancelled: [], teardown: [], failed: [] };
  /* "connecting", then "ready" or "failed". The initialize result is kept as the host gave it. */
  var phase = "connecting", initialized = null;
  /* Methods the host answered -32601 ("Method not found"): off for the rest of the page's life, on any host. */
  var off = {};
  /* The backstop for the user-action rule: nothing reaches the model before the user has pressed or typed. The rule
     itself is the page's: it calls sendMessage and updateContext only from its own click and key handlers. */
  var acted = false;

  function has(object, key) { return Object.prototype.hasOwnProperty.call(object, key); }
  function post(message) { window.parent.postMessage(message, "*"); }
  function notify(method, params) { post({ jsonrpc: "2.0", method: method, params: params }); }
  function failure(code, message) { var error = new Error(message); error.code = code; return error; }
  function request(method, params) {
    return new Promise(function (resolve, reject) {
      var id = nextId++;
      var timer = has(TIMEOUTS, method) ? setTimeout(function () {
        if (!has(pending, id)) return;
        delete pending[id];
        reject(failure("timeout", "The host did not answer " + method + " in time."));
      }, TIMEOUTS[method]) : null;
      pending[id] = { method: method, resolve: resolve, reject: reject, timer: timer };
      post({ jsonrpc: "2.0", id: id, method: method, params: params });
    });
  }
  /* The host's answer to one of ours. A JSON-RPC error keeps its numeric code. */
  function settle(message) {
    if (!has(pending, message.id)) return; // never asked, or already timed out
    var waiting = pending[message.id];
    delete pending[message.id];
    clearTimeout(waiting.timer);
    if (message.error) {
      var code = typeof message.error.code === "number" ? message.error.code : "error";
      if (code === -32601) off[waiting.method] = true;
      waiting.reject(failure(code, typeof message.error.message === "string" ? message.error.message : "The host refused."));
    }
    else waiting.resolve(message.result);
  }
  function emit(kind, value) { handlers[kind].slice().forEach(function (fn) { fn(value); }); }
  function merge(over) {
    var merged = {};
    [context, over].forEach(function (part) { Object.keys(part || {}).forEach(function (key) { merged[key] = part[key]; }); });
    context = merged;
    emit("context", context);
  }
  /* Height only. The page fills whatever width it is given, and a host applies a width it is told: one measured
     while a scrollbar is showing would narrow the frame a little more each time the page grows. */
  function reportSize() {
    var height = document.body.offsetHeight;
    if (height === lastHeight) return;
    lastHeight = height;
    notify("ui/notifications/size-changed", { height: height });
  }

  /* A request from the host: ping, teardown (the page's handlers run in the order given, then the answer), and
     "Method not found" for anything else. */
  function hostRequest(message) {
    if (message.method === "ping") return post({ jsonrpc: "2.0", id: message.id, result: {} });
    if (message.method === "ui/resource-teardown") {
      try { emit("teardown", {}); }
      finally { post({ jsonrpc: "2.0", id: message.id, result: {} }); }
      return;
    }
    post({ jsonrpc: "2.0", id: message.id, error: { code: -32601, message: "Method not found" } });
  }

  window.addEventListener("message", function (event) {
    if (event.source !== window.parent) return;
    var message = event.data;
    if (!message || typeof message !== "object" || message.jsonrpc !== "2.0") return;
    if (phase === "failed") return; // the page said it could not connect, and stays that way
    if (typeof message.method !== "string") { if (message.id !== undefined) settle(message); return; }
    if (message.id !== undefined && message.id !== null) return hostRequest(message);
    var params = message.params && typeof message.params === "object" ? message.params : {};
    if (message.method === "ui/notifications/tool-result") emit("result", params);
    else if (message.method === "ui/notifications/tool-input") emit("input", (params.arguments && typeof params.arguments === "object") ? params.arguments : {});
    else if (message.method === "ui/notifications/tool-cancelled") emit("cancelled", { reason: typeof params.reason === "string" ? params.reason.slice(0, 200) : "" });
    else if (message.method === "ui/notifications/host-context-changed") merge(params);
    // any other notification is ignored
  });

  function act() { acted = true; }
  window.addEventListener("pointerdown", act, true);
  window.addEventListener("keydown", act, true);

  /* A refused or unanswered handshake fails the page: it says so (onFailed) and sends nothing more. */
  var ready = request("ui/initialize", { protocolVersion: "2026-01-26", appInfo: info, appCapabilities: {} }).then(function (result) {
    initialized = result && typeof result === "object" ? result : {};
    phase = "ready";
    notify("ui/notifications/initialized");
    merge(initialized.hostContext);
    if (window.ResizeObserver) new ResizeObserver(reportSize).observe(document.body);
    reportSize();
    return initialized;
  }, function (error) {
    phase = "failed";
    emit("failed", error);
    throw error;
  });
  ready.catch(function () {});

  /* What the host declared at the handshake ([T] McpUiHostCapabilities), method by method. */
  function capabilities() {
    var c = initialized && initialized.hostCapabilities;
    return c && typeof c === "object" ? c : {};
  }
  function present(value) { return value !== undefined && value !== null; }
  function declared(method) {
    var c = capabilities();
    if (method === "tools/call") return present(c.serverTools);
    if (method === "ui/message") return present(c.message) && present(c.message.text);
    if (method === "ui/update-model-context") return present(c.updateModelContext) && present(c.updateModelContext.text);
    return false;
  }
  function allowed(method) {
    if (phase !== "ready" || off[method]) return false;
    if (declared(method)) return true;
    var host = initialized.hostInfo;
    return !!host && typeof host.name === "string" && has(COMPAT, host.name + "|" + method);
  }
  /* Why a host-bound request may not go, or null when it may. */
  function refusal(method, toModel) {
    if (toModel && !acted) return failure("no-gesture", "Nothing reaches the model before the user acts.");
    if (!allowed(method)) return failure("unsupported", "The host does not offer " + method + ".");
    return null;
  }

  return {
    ready: ready,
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
    callTool: function (name, args) {
      var refused = refusal("tools/call", false);
      return refused ? Promise.reject(refused) : request("tools/call", { name: name, arguments: args });
    },
    sendMessage: function (text) {
      var refused = refusal("ui/message", true);
      return refused ? Promise.reject(refused) : request("ui/message", { role: "user", content: [{ type: "text", text: text }] });
    },
    /* Best effort: never rejects. Resolves { sent: true } once the host took it, else { sent: false, code }. */
    updateContext: function (text) {
      var refused = refusal("ui/update-model-context", true);
      if (refused) return Promise.resolve({ sent: false, code: refused.code });
      return request("ui/update-model-context", { content: [{ type: "text", text: text }] })
        .then(function () { return { sent: true }; }, function (error) { return { sent: false, code: error.code }; });
    },
  };
}
createApp.pure = {}; /* DOM-free helpers, open to the development host's table cases; later phases fill it */

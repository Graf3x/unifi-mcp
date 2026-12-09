/* The view's side of MCP Apps (io.modelcontextprotocol/ui, 2026-01-26): JSON-RPC over postMessage with the host that
   frames this page. It knows nothing about what the view shows. */
function createApp(info) {
  "use strict";
  var nextId = 1, pending = {}, context = null, lastHeight = -1;
  var handlers = { result: [], input: [], context: [] };

  function post(message) { window.parent.postMessage(message, "*"); }
  function notify(method, params) { post({ jsonrpc: "2.0", method: method, params: params }); }
  function request(method, params) {
    return new Promise(function (resolve, reject) {
      var id = nextId++;
      pending[id] = { resolve: resolve, reject: reject };
      post({ jsonrpc: "2.0", id: id, method: method, params: params });
    });
  }
  function emit(kind, value) { handlers[kind].forEach(function (fn) { fn(value); }); }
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

  window.addEventListener("message", function (event) {
    if (event.source !== window.parent) return;
    var message = event.data;
    if (!message || message.jsonrpc !== "2.0") return;
    if (message.method === undefined) {
      var waiting = pending[message.id];
      if (!waiting) return;
      delete pending[message.id];
      if (message.error) waiting.reject(new Error(typeof message.error.message === "string" ? message.error.message : "The host refused."));
      else waiting.resolve(message.result);
    }
    else if (message.method === "ui/notifications/tool-result") emit("result", message.params || {});
    else if (message.method === "ui/notifications/tool-input") emit("input", (message.params && message.params.arguments) || {});
    else if (message.method === "ui/notifications/host-context-changed") merge(message.params);
    else if (message.id !== undefined) post({ jsonrpc: "2.0", id: message.id, result: {} }); // a request from the host, such as a ping
  });

  var ready = request("ui/initialize", { protocolVersion: "2026-01-26", appInfo: info, appCapabilities: {} }).then(function (result) {
    notify("ui/notifications/initialized");
    merge(result && result.hostContext);
    if (window.ResizeObserver) new ResizeObserver(reportSize).observe(document.body);
    reportSize();
    return result;
  });
  ready.catch(function () {}); // a host that refuses the handshake leaves the page as it is

  return {
    ready: ready,
    onResult: function (fn) { handlers.result.push(fn); },
    onInput: function (fn) { handlers.input.push(fn); },
    onContext: function (fn) { handlers.context.push(fn); if (context) fn(context); },
    callTool: function (name, args) { return request("tools/call", { name: name, arguments: args }); },
    sendMessage: function (text) { return request("ui/message", { role: "user", content: [{ type: "text", text: text }] }); },
    updateContext: function (text) { return request("ui/update-model-context", { content: [{ type: "text", text: text }] }).catch(function () {}); },
  };
}
createApp.pure = {}; /* DOM-free helpers, open to the development host's table cases; later phases fill it */

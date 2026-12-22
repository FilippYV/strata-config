/* Pure helpers for the manager's /chat page.
 *
 * No DOM access here, so Node tests can cover labels and state normalization.
 */
(function (root, factory) {
  if (typeof module === "object" && module.exports) module.exports = factory();
  else root.ChatView = factory();
})(typeof globalThis !== "undefined" ? globalThis : this, function () {
  "use strict";

  function pad(n) { return n < 10 ? "0" + n : "" + n; }

  function formatTime(ts) {
    var n = Number(ts) || 0;
    if (n <= 0) return "--:--";
    var d = new Date(n * 1000);
    return pad(d.getHours()) + ":" + pad(d.getMinutes());
  }

  function authorLabel(msg) {
    if (!msg) return "?";
    if (msg.out) return "Вы";
    return msg.from ? String(msg.from) : "?";
  }

  function statusLabel(msg) {
    if (!msg || !msg.out) return "";
    var st = String(msg.status || "");
    if (!st) return "";
    if (st === "sending") return "отправка…";
    if (st === "sent") return "доставлено";
    if (st.indexOf("failed") === 0) return "ошибка " + st.slice(6).replace(/^[\s:]+/, "");
    return st;
  }

  function tabTitle(tab) {
    return (tab && tab.name) ? String(tab.name) : "Чат";
  }

  function peerLabel(tab) {
    var peer = (tab && tab.peer) ? String(tab.peer) : "";
    if (!peer) return "локально";
    return "→ " + peer;
  }

  // compact file size for image messages, e.g. 340 KB / 2.4 MB
  function formatSize(bytes) {
    var n = Number(bytes) || 0;
    if (n <= 0) return "";
    if (n < 1024) return n + " B";
    if (n < 1024 * 1024) return Math.max(1, Math.round(n / 1024)) + " KB";
    return (n / (1024 * 1024)).toFixed(1) + " MB";
  }

  // normalize whatever /manager/chat returned into a stable shape for the page
  function normalizeState(data) {
    var src = (data && typeof data === "object") ? data : {};
    var tabs = [];
    var rawTabs = Array.isArray(src.tabs) ? src.tabs : [];
    for (var i = 0; i < rawTabs.length; i++) {
      var t = rawTabs[i] || {};
      var msgs = [];
      var rawMsgs = Array.isArray(t.messages) ? t.messages : [];
      for (var j = 0; j < rawMsgs.length; j++) {
        var m = rawMsgs[j] || {};
        var kind = m.kind === "image" ? "image" : "text";
        msgs.push({
          id: m.id ? String(m.id) : "",
          from: m.from ? String(m.from) : "",
          text: m.text == null ? "" : String(m.text),
          kind: kind,
          mime: m.mime ? String(m.mime) : "",
          name: m.name ? String(m.name) : "",
          size: Number(m.size) || 0,
          hasFile: m.has_file === undefined ? true : !!m.has_file,
          status: m.status ? String(m.status) : "",
          ts: Number(m.ts) || 0,
          out: !!m.out
        });
      }
      tabs.push({
        id: t.id ? String(t.id) : "",
        name: t.name ? String(t.name) : "Чат",
        peer: t.peer ? String(t.peer) : "",
        messages: msgs
      });
    }
    return {
      ok: !!src.ok,
      me: src.me ? String(src.me) : "",
      rev: Number(src.rev) || 0,
      tabs: tabs
    };
  }

  return {
    formatTime: formatTime,
    authorLabel: authorLabel,
    statusLabel: statusLabel,
    tabTitle: tabTitle,
    peerLabel: peerLabel,
    formatSize: formatSize,
    normalizeState: normalizeState
  };
});

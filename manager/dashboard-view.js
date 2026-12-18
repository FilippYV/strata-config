/* Pure view-model for the manager dashboard strip/hero/cards.
 *
 * The page must tell a model load from a model unload and must never paint a raw
 * log line ("switch did not finish ...") as the current swap state. Keeping the
 * derivation here, without DOM access, lets Node test every state the manager
 * reports (including the old state shape without `phase`).
 */
(function (root, factory) {
  if (typeof module === "object" && module.exports) module.exports = factory();
  else root.DashboardView = factory();
})(typeof globalThis !== "undefined" ? globalThis : this, function () {
  "use strict";

  var PHASES = { loading: true, unloading: true };

  function phaseOf(s) {
    s = s || {};
    if (PHASES[s.phase]) return s.phase;
    // an older manager only had swap_running + active, and every swap was a load
    return s.swap_running ? "loading" : "";
  }

  function presetOf(s, phase) {
    s = s || {};
    phase = phase || phaseOf(s);
    if (s.phase_preset) return s.phase_preset;
    if (phase === "loading") return s.active || s.wanted || "";
    if (phase === "unloading") return s.loaded_preset || s.active || "";
    return "";
  }

  function stopPending(s) { return !!(s && s.stop_pending); }

  function isRunning(s) {
    // any transition (loading another preset or unloading) means the old model is
    // not serving: the top strip/hero already paints the transition itself
    return !!(s && s.loaded_preset) && !phaseOf(s);
  }

  function secondsOf(s) {
    var n = Number(s && s.phase_seconds);
    return isFinite(n) && n > 0 ? Math.floor(n) : 0;
  }

  function duration(n) {
    return n > 0 ? " · " + n + " с" : "";
  }

  function ctxText(tokens) {
    var n = Number(tokens) || 0;
    return n > 0 ? Math.round(n / 1024) + "K" : "—";
  }

  function mode(s) {
    var phase = phaseOf(s);
    if (phase === "loading") return "LOADING";
    if (phase === "unloading") return "UNLOADING";
    if (stopPending(s)) return "STOPPING";
    if (isRunning(s)) return "RUNNING";
    return "STOPPED";
  }

  function swapView(s) {
    s = s || {};
    var phase = phaseOf(s);
    var preset = presetOf(s, phase);
    if (phase === "loading") {
      return {
        kind: "loading",
        dot: "warn",
        anim: true,
        text: "Загрузка " + (preset || "…") + duration(secondsOf(s)) +
          (stopPending(s) ? " · затем выгрузка" : "")
      };
    }
    if (phase === "unloading") {
      return {
        kind: "unloading",
        dot: "warn",
        anim: true,
        text: "Выгрузка " + (preset || "модели") + duration(secondsOf(s))
      };
    }
    if (stopPending(s)) {
      return { kind: "stopping", dot: "warn", anim: true, text: "Остановка запрошена · ожидание" };
    }
    if (isRunning(s)) {
      return { kind: "running", dot: "ok", anim: false, text: "Модель загружена · " + s.loaded_preset };
    }
    return { kind: "stopped", dot: "err", anim: false, text: "Движок остановлен" };
  }

  function hero(s) {
    s = s || {};
    var phase = phaseOf(s);
    var preset = presetOf(s, phase);
    if (phase === "loading") {
      return {
        className: "loading",
        label: "Сейчас загружается",
        model: "загрузка " + (preset || "…") + duration(secondsOf(s)),
        canon: "—",
        ctx: "—",
        image: false,
        engine: s.engine_state || "—"
      };
    }
    if (phase === "unloading") {
      return {
        className: "loading",
        label: "Сейчас выгружается",
        model: "выгрузка " + (preset || "модели") + duration(secondsOf(s)),
        canon: s.loaded_model || "—",
        ctx: ctxText(s.context),
        image: !!s.image,
        engine: s.engine_state || "—"
      };
    }
    if (stopPending(s)) {
      return {
        className: "loading",
        label: "Сейчас запущено",
        model: "остановка запрошена",
        canon: s.loaded_model || "—",
        ctx: ctxText(s.context),
        image: !!s.image,
        engine: s.engine_state || "—"
      };
    }
    if (isRunning(s)) {
      return {
        className: "",
        label: "Сейчас запущено",
        model: s.loaded_preset,
        canon: s.loaded_model || "—",
        ctx: ctxText(s.context),
        image: !!s.image,
        engine: s.engine_state || "—"
      };
    }
    return {
      className: "stopped",
      label: "Сейчас запущено",
      model: "engine stopped",
      canon: "—",
      ctx: "—",
      image: false,
      engine: s.engine_state || "—"
    };
  }

  // "run" | "load" | "unload" | "idle" for a model card
  function modelState(id, s) {
    var phase = phaseOf(s);
    var preset = presetOf(s, phase);
    if (phase === "loading" && preset === id) return "load";
    if (phase === "unloading" && preset === id) return "unload";
    if (isRunning(s) && s.loaded_preset === id) return "run";
    return "idle";
  }

  function queueCount(s) {
    s = s || {};
    var current = presetOf(s, phaseOf(s));
    return s.wanted && s.wanted !== s.loaded_preset && s.wanted !== current ? 1 : 0;
  }

  // ---- model cards: group by model, smallest context first -----------------

  // "qwen4-ud-q8-256k" -> "qwen4-ud-q8"; "1080ti-gyro-m-uncensored-k8v4-1m" ->
  // "1080ti-gyro-m-uncensored-k8v4". Only a trailing context token is removed,
  // so quant names like k8v4 / q8_0 stay part of the model key.
  function modelBaseId(id) {
    var s = String(id == null ? "" : id);
    var base = s.replace(/-(?:\d+(?:\.\d+)?[km])$/i, "");
    return base || s;
  }

  // Group title from the manager's model name with the context token removed:
  // "Gyro-M uncensored 256k k8v4 vision-cpu (GTX 1080 Ti only)" ->
  // "Gyro-M uncensored k8v4 vision-cpu (GTX 1080 Ti only)".
  function modelGroupTitle(name, key) {
    var raw = String(name == null ? "" : name);
    if (!raw.trim()) return String(key || "");
    var t = raw
      .replace(/\b\d+(?:\.\d+)?[km]\b/gi, " ")
      .replace(/\s+/g, " ")
      .replace(/\s+([,;)])/g, "$1")
      .replace(/\(\s*\)/g, "")
      .trim();
    return t || String(key || "");
  }

  // [{key, title, items}] — one group per model, items sorted by n_ctx ascending
  // (128K, 256K, 512K, 1M); models without a context go last.
  function groupModels(models) {
    var list = Array.isArray(models) ? models : [];
    var map = {};
    var order = [];
    for (var i = 0; i < list.length; i++) {
      var m = list[i];
      if (!m || !m.id) continue;
      var meta = m.meta || {};
      var key = modelBaseId(m.id);
      var g = map[key];
      if (!g) {
        g = { key: key, title: "", items: [] };
        map[key] = g;
        order.push(key);
      }
      var title = meta.name ? modelGroupTitle(meta.name, key) : "";
      if (title && (!g.title || g.title === g.key)) g.title = title;
      g.items.push(m);
    }
    var out = [];
    for (var j = 0; j < order.length; j++) {
      var grp = map[order[j]];
      if (!grp.title) grp.title = grp.key;
      grp.items.sort(function (a, b) {
        var ca = Number(a.meta && a.meta.n_ctx) || 0;
        var cb = Number(b.meta && b.meta.n_ctx) || 0;
        if (ca !== cb) {
          if (ca === 0) return 1;
          if (cb === 0) return -1;
          return ca - cb;
        }
        var ia = String(a.id || "");
        var ib = String(b.id || "");
        return ia < ib ? -1 : ia > ib ? 1 : 0;
      });
      out.push(grp);
    }
    return out;
  }

  // Compact context label for a model card: 131072 -> "128K", 1048576 -> "1M".
  function ctxLabel(tokens) {
    var n = Number(tokens) || 0;
    if (n <= 0) return "—";
    if (n >= 1048576 && n % 1048576 === 0) return (n / 1048576) + "M";
    if (n >= 1024) return Math.round(n / 1024) + "K";
    return String(n);
  }

  return {
    phaseOf: phaseOf,
    presetOf: presetOf,
    isRunning: isRunning,
    stopPending: stopPending,
    mode: mode,
    swapView: swapView,
    hero: hero,
    modelState: modelState,
    queueCount: queueCount,
    ctxText: ctxText,
    modelBaseId: modelBaseId,
    modelGroupTitle: modelGroupTitle,
    groupModels: groupModels,
    ctxLabel: ctxLabel
  };
});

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
    ctxText: ctxText
  };
});

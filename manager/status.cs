// Background polls for metrics, engine status, GPUs, plus UI getters.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace StrataManager
{
  internal partial class Manager
  {
    private Timer metricsTimer;
    private Timer statusTimer;
    private Timer gpuTimer;
    private Timer idleTimer;
    // one reentrancy guard per tick: timer callbacks may overlap when a tick is
    // slow (CLI calls up to ~25 s), TryEnter skips the tick instead of piling up
    private readonly object metricsTickGate = new object();
    private readonly object statusTickGate = new object();
    private readonly object gpuTickGate = new object();
    // guards the nvidia row list: the gpu timer replaces it, the UI enumerates it
    private readonly object nvidiaGate = new object();

    public double ManagerMib { get { return managerBytes / 1048576.0; } }
    // NvidiaTick swaps a whole list in, so hand out a copy: the UI enumerates it while
    // the gpu timer may replace the instance
    public List<string> NvidiaLines { get { lock (nvidiaGate) { return new List<string>(nvidia); } } }
    public long HostPid { get { return hostPid; } }
    public long ServerPid { get { return childPid; } }

    // called from the UI ticker: refreshes the engine state on a pool thread so the
    // window never waits on the HTTP probe (up to 1.5 s)
    public void RequestModelRefresh()
    {
      ThreadPool.QueueUserWorkItem(delegate(object o) { try { ProbeNow(); } catch { } });
    }

    private void StartTimers()
    {
      // re-entrant: ApplyConfig calls it after a hot reload, so dispose the old timers first
      StopTimers();
      metricsTimer = new Timer(delegate(object o) {
        if (!Monitor.TryEnter(metricsTickGate)) return;
        try { MetricsTick(); } catch { } finally { Monitor.Exit(metricsTickGate); }
      }, null, 200, Cfg.MetricsPollMs);
      statusTimer = new Timer(delegate(object o) {
        if (!Monitor.TryEnter(statusTickGate)) return;
        try { StatusTick(); } catch { } finally { Monitor.Exit(statusTickGate); }
      }, null, 400, Cfg.StatusPollMs);
      gpuTimer = new Timer(delegate(object o) {
        if (!Monitor.TryEnter(gpuTickGate)) return;
        try { NvidiaTick(); } catch { } finally { Monitor.Exit(gpuTickGate); }
      }, null, 1000, Cfg.GpuPollMs);
      idleTimer = new Timer(delegate(object o) { try { IdleTick(); } catch { } }, null, 1000, 10000);
    }

    private void StopTimers()
    {
      DisposeTimer(ref metricsTimer);
      DisposeTimer(ref statusTimer);
      DisposeTimer(ref gpuTimer);
      DisposeTimer(ref idleTimer);
    }

    private static void DisposeTimer(ref Timer t)
    {
      if (t == null) return;
      try { t.Dispose(); } catch { }
      t = null;
    }

    public void ValidatePresets()
    {
      string so, se;
      Eng.RunCli("launch --list-presets --output json", 15000, out so, out se);
      Dictionary<string, object> d = Json.Parse(so);
      if (d == null) { LogLine("preset list unavailable"); return; }
      HashSet<string> names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      foreach (object o in Json.List(Json.Get(d, "presets"))) {
        string n = Json.Str(Json.Dict(o), "name", "");
        if (n.Length > 0) names.Add(n);
      }
      foreach (Spec s in Specs) {
        // a model with its own launch list does not need a saved Strata preset
        s.PresetMissing = !names.Contains(s.Preset) && (s.Launch == null || s.Launch.Count == 0);
        if (s.PresetMissing) LogLine("preset missing: " + s.Preset + " (" + s.Id + ")");
      }
    }

    public void MetricsTick()
    {
      Dictionary<string, object> m = Eng.Metrics(RouterBound ? Cfg.EnginePort : Cfg.PublicPort);
      if (m == null) {
        metrics = null;
        histDecode = new double[0];
        histPrefill = new double[0];
        return;
      }
      metrics = m;
      // the engine returns history as either {"tok_s":[...],"prefill_tok_s_mean":[...]}
      // (current) or as a list of per-sample maps (older); accept both
      object histRaw = Json.Get(m, "history");
      Dictionary<string, object> histMap = Json.Dict(histRaw);
      if (histMap != null) {
        histDecode = Json.Numbers(Json.Get(histMap, "tok_s"));
        histPrefill = Json.Numbers(Json.Get(histMap, "prefill_tok_s_mean"));
      } else {
        List<object> hist = Json.List(histRaw);
        Dictionary<string, object> h = hist.Count > 0 ? Json.Dict(hist[hist.Count - 1]) : null;
        histDecode = h != null ? Json.Numbers(Json.Get(h, "tok_s")) : new double[0];
        histPrefill = h != null ? Json.Numbers(Json.Get(h, "prefill_tok_s_mean")) : new double[0];
      }
      managerBytes = Process.GetCurrentProcess().WorkingSet64;
    }

    public void StatusTick()
    {
      Dictionary<string, object> d = Eng.StatusCli();
      List<object> running = d != null ? Json.List(Json.Get(d, "running")) : new List<object>();
      if (running.Count == 0) {
        // launch --status lags behind a start: only clear the pids when the engine
        // is really gone, otherwise the dashboard loses pid 0/0 while it is serving
        if (ProbeNow() == null) {
          // the engine vanished (crash/kill): whatever was warm is gone with it
          profileSlug = "";
          runningPreset = "";
          hostPid = 0;
          childPid = 0;
          ClearWarm();
          NoteEngineGone();
        }
        return;
      }
      Dictionary<string, object> first = Json.Dict(running[0]);
      profileSlug = Json.Str(first, "profile", "");
      string name = Json.Str(first, "name", "");
      runningPreset = ResolveRunningName(name, profileSlug);
      Dictionary<string, object> rt = Eng.RuntimeStatus(profileSlug.Length > 0 ? profileSlug : "launch-" + name);
      if (rt != null) {
        hostPid = (long)Json.Num(rt, "host_pid", 0);
        childPid = (long)Json.Num(rt, "child_pid", 0);
      }
      ProbeResult p = ProbeNow();
      if (p != null && p.Loaded) {
        lock (gate) {
          // an idle engine adopted by canonical fallback may name the twin card
          // (V100 vs 1080 Ti): the running launch profile name corrects it once
          if (runningPreset.Length > 0 && !customLoaded && wanted == null && active == null) {
            Spec rs = FindByPreset(runningPreset);
            if (rs != null && Serves(p, rs) && !string.Equals(loadedDone, rs.Preset, StringComparison.OrdinalIgnoreCase))
              loadedDone = rs.Preset;
          }
          if (loadedDone == null && !customLoaded) loadedDone = PresetForProbe(p);
          Monitor.PulseAll(gate);
        }
      }
    }

    private void NvidiaTick()
    {
      List<string> lines = Eng.Nvidia();
      if (lines.Count > 0) lock (nvidiaGate) { nvidia = lines; }
    }

    public double DecodeNow()
    {
      Dictionary<string, object> live = Json.Dict(Json.Get(metrics, "live"));
      if (live != null) {
        double v = Json.Num(live, "tok_s", 0);
        if (v > 0) return v;
        v = Json.Num(live, "tok_s_mean", 0);
        if (v > 0) return v;
      }
      return DecodeLast();
    }

    public double DecodeLast()
    {
      double v = Json.LastNonZero(histDecode);
      if (v > 0) return v;
      double dec, pre;
      LastRequestSpeeds(out dec, out pre);
      return dec;
    }

    // newest request's decode/prefill speed from the engine /metrics requests list
    // (same numbers the dashboard's Monitor "last" row shows)
    private void LastRequestSpeeds(out double dec, out double pre)
    {
      dec = 0; pre = 0;
      List<object> reqs = Json.List(Json.Get(metrics, "requests"));
      if (reqs.Count == 0) return;
      Dictionary<string, object> r = Json.Dict(reqs[0]);
      if (r == null) return;
      double outTok = Json.Num(r, "output_tokens", 0);
      double decMs = Json.Num(r, "decode_ms", 0);
      if (outTok > 0 && decMs > 0) dec = outTok / (decMs / 1000.0);
      double newTok = Json.Num(r, "prompt_read", 0);
      if (newTok <= 0) {
        newTok = Json.Num(r, "prompt_tokens", 0) - Json.Num(r, "reused", 0);
        if (newTok < 0) newTok = 0;
      }
      double promptMs = Json.Num(r, "prompt_ms", 0);
      if (newTok > 0 && promptMs > 0) pre = newTok / (promptMs / 1000.0);
    }

    public double PrefillLast()
    {
      Dictionary<string, object> live = Json.Dict(Json.Get(metrics, "live"));
      if (live != null) {
        double v = Json.Num(live, "prefill_tok_s_mean", 0);
        if (v > 0) return v;
      }
      double hv = Json.LastNonZero(histPrefill);
      if (hv > 0) return hv;
      double dec, pre;
      LastRequestSpeeds(out dec, out pre);
      return pre;
    }

    public double[] DecodeHistory() { return histDecode; }

    // the engine's own live state from /metrics (generating, idle, ...): reported in
    // /manager/state so a client can tell a running request apart from an idle model
    public string EngineLiveState()
    {
      Dictionary<string, object> live = Json.Dict(Json.Get(metrics, "live"));
      return live != null ? Json.Str(live, "state", "") : "";
    }

    public Dictionary<string, object> EngineInfo() { return Json.Dict(Json.Get(metrics, "engine")); }

    public List<Dictionary<string, object>> Gpus()
    {
      Dictionary<string, object> hw = Json.Dict(Json.Get(metrics, "hardware"));
      if (hw == null) return new List<Dictionary<string, object>>();
      List<Dictionary<string, object>> res = new List<Dictionary<string, object>>();
      foreach (object o in Json.List(Json.Get(hw, "gpus"))) {
        Dictionary<string, object> g = Json.Dict(o);
        if (g != null) res.Add(g);
      }
      return res;
    }

    public double RamUsed()
    {
      Dictionary<string, object> hw = Json.Dict(Json.Get(metrics, "hardware"));
      return hw != null ? Json.Num(hw, "ram_used", 0) : 0;
    }

    public double RamTotal()
    {
      Dictionary<string, object> hw = Json.Dict(Json.Get(metrics, "hardware"));
      return hw != null ? Json.Num(hw, "ram_total", 0) : 0;
    }

    public double CpuPct()
    {
      Dictionary<string, object> hw = Json.Dict(Json.Get(metrics, "hardware"));
      return hw != null ? Json.Num(hw, "cpu", 0) : 0;
    }

    // The status CLI reports what it last wrote, not what the worker is doing right
    // now: right after a launch it still says "nothing running" while the engine is
    // being started. Clearing `wanted`/`active` here aborted that request after ~8 s
    // (the old "switch did not finish" right after startup) and made a 90 s load look
    // like a dead swap. Only a transition that is really idle may drop the loaded
    // model; `wanted`/`active` belong to the worker and the stop path.
    internal void NoteEngineGone()
    {
      lock (gate) {
        if (phase.Length > 0 || active != null || stopPending) return;
        string was = loadedDone;
        loadedDone = null;
        loadedCanonical = null;
        loadedCtx = 0;
        loadedImage = false;
        customLoaded = false;
        // drop a request for the model that just vanished (otherwise the worker
        // would reload it in a loop); a request for another model — or a request
        // queued before the first start — stays queued
        if (wanted != null && was != null && wanted == was) wanted = null;
        active = null;
        forceStop = false;      // otherwise the next worker run stops the engine by itself
        errLine = "";
        Monitor.PulseAll(gate);
      }
    }
  }
}

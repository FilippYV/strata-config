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
      List<object> hist = Json.List(Json.Get(m, "history"));
      Dictionary<string, object> h = hist.Count > 0 ? Json.Dict(hist[hist.Count - 1]) : null;
      histDecode = h != null ? Json.Numbers(Json.Get(h, "tok_s")) : new double[0];
      histPrefill = h != null ? Json.Numbers(Json.Get(h, "prefill_tok_s_mean")) : new double[0];
      managerBytes = Process.GetCurrentProcess().WorkingSet64;
    }

    public void StatusTick()
    {
      Dictionary<string, object> d = Eng.StatusCli();
      List<object> running = d != null ? Json.List(Json.Get(d, "running")) : new List<object>();
      if (running.Count == 0) {
        profileSlug = "";
        hostPid = 0;
        childPid = 0;
        if (ProbeNow() == null) {
          // the engine vanished (crash/kill): whatever was warm is gone with it
          ClearWarm();
          lock (gate) {
            loadedDone = null;
            loadedCanonical = null;
            loadedCtx = 0;
            loadedImage = false;
            customLoaded = false;   // nothing is running: the custom card is gone too
            wanted = null;          // a queued request would load an engine nobody asked for
            active = null;          // an in-flight transition must see this and abort
            forceStop = false;      // otherwise its next run stops the engine by itself
            errLine = "";
            Monitor.PulseAll(gate);
          }
        }
        return;
      }
      Dictionary<string, object> first = Json.Dict(running[0]);
      profileSlug = Json.Str(first, "profile", "");
      string name = Json.Str(first, "name", "");
      Dictionary<string, object> rt = Eng.RuntimeStatus(profileSlug.Length > 0 ? profileSlug : "launch-" + name);
      if (rt != null) {
        hostPid = (long)Json.Num(rt, "host_pid", 0);
        childPid = (long)Json.Num(rt, "child_pid", 0);
      }
      ProbeResult p = ProbeNow();
      if (p != null && p.Loaded) {
        lock (gate) {
          if (loadedDone == null && !customLoaded) loadedDone = CanonicalToPreset(p.Id);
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

    public double DecodeLast() { return Json.LastNonZero(histDecode); }

    public double PrefillLast()
    {
      Dictionary<string, object> live = Json.Dict(Json.Get(metrics, "live"));
      if (live != null) {
        double v = Json.Num(live, "prefill_tok_s_mean", 0);
        if (v > 0) return v;
      }
      return Json.LastNonZero(histPrefill);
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
  }
}

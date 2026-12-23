// Manager core: state, swap queue, model requests, idle eviction, log.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Globalization;
using System.Threading;

namespace StrataManager
{
  internal partial class Manager
  {
    public Config Cfg;
    public Engine Eng;
    public List<Group> Groups = new List<Group>();
    public List<Spec> Specs = new List<Spec>();
    public ChatStore Chat;

    private Dictionary<string, Spec> byId = new Dictionary<string, Spec>();
    private Dictionary<string, Spec> byPreset = new Dictionary<string, Spec>();
    private string configProfile = "";
    private readonly object gate = new object();
    // serializes every engine stop/start transition (worker swap, custom launch,
    // idle eviction, /manager/stop) so only one runs at a time
    private readonly object swapGate = new object();

    // the preset the worker is actively loading (null while it waits for a request)
    private string active;

    // FIFO model/launch queue. Every request installs or joins a job synchronously
    // under `gate`; the worker claims the head only when forwarding == 0, so an
    // active stream is never stopped under its client. There is no last-request-wins:
    // a request waits for its turn instead of overwriting a newer/older one.
    internal sealed class Job
    {
      public string Preset;
      public bool Force;        // RestartEngine/RestartModel: reload even if loaded
      public bool Custom;       // launch card from the editor (Spec is not in router)
      public bool SavedPreset;  // custom card carrying --save-preset
      public Spec Spec;
      public string State = "queued"; // queued, loading, ready, failed, cancelled
      public DateTime EnqueuedAt = DateTime.UtcNow;
      public DateTime? LoadStartedAt;
      public string Error = "";
      public int Waiters;
      public bool CancelRequested;
      public bool WaitLogged;
    }
    private readonly List<Job> queue = new List<Job>();
    private Job activeJob;

    // engine transition shown by the UI: "" (idle), "loading" or "unloading".
    // `active` stays the worker's loading preset; the stop path keeps its own preset
    // because loadedDone is only cleared when the CLI has actually stopped the engine.
    private string phase = "";
    private string phasePreset = "";
    private int phaseStarted;
    // a stop accepted by the API but still queued behind the worker transition
    private bool stopPending;
    // model named by the unloading strip while a loading transition is aborted
    private string stopPreset = "";
    private string loadedDone;
    private string loadedCanonical;
    private int loadedCtx;
    private bool loadedImage;
    private bool stopping;
    // set while the engine serves an unsaved custom launch card: the preset name is
    // not registered anywhere, so it must never satisfy a WaitFor() for a real model
    private bool customLoaded;

    private Dictionary<string, object> metrics;
    private double[] histDecode = new double[0];
    private double[] histPrefill = new double[0];
    private List<string> nvidia = new List<string>();
    private long managerBytes;
    private long hostPid;
    private long childPid;
    private string profileSlug = "";
    // preset the running engine's launch profile names (strata launch --status "name"):
    // tells apart models that share one canonical id and context (V100 vs 1080 Ti cards)
    private string runningPreset = "";
    private string errLine = "";
    private readonly List<string> log = new List<string>();
    // serializes appends/rotation of swaps.log; LogLine is called from many threads
    private readonly object logFileGate = new object();
    private long lastActivity = DateTime.UtcNow.Ticks;
    // model requests currently being served (waiting for a swap, prefilling, streaming):
    // idle eviction must not stop the engine under them, and the idle countdown starts
    // when the last one finishes, not when it arrived
    private int inFlight;
    // requests actually reserved on the engine (including warm-up and requests whose
    // job just became ready, reserved atomically by the worker): the worker waits for
    // this to reach 0 before switching models, so waiting requests do not block a swap
    // while active streams are never torn down under a client
    private int forwarding;

    private bool idleEnabled;
    private int idleMinutes;
    private string selectedId = "";
    // warm-up gate: every engine start/stop resets it, the first model request takes it
    // and runs one short chat before the caller's prompt is forwarded (see EnsureWarm)
    private readonly object warmGate = new object();
    private string warmCanonical;   // the engine is warm for this canonical id
    private string warmFailedFor;   // a failed warm-up must not stall every following request
    private long warmFailedAt;
    private int warmLastSeconds;
    public bool RouterBound;

    private HttpListener listener;
    private Thread worker;
    private Thread routerThread;

    public Manager(Config c)
    {
      Cfg = c;
      Eng = new Engine(c);
      idleEnabled = c.IdleEnabled;
      idleMinutes = c.IdleMinutes;
      Specs = new List<Spec>(c.Models);
      foreach (Spec s in c.Models) { byId[s.Id] = s; byPreset[s.Preset] = s; }
      Groups = Loader.LoadGroups(c);
      configProfile = c.ConfigProfile;
      if (Groups.Count > 0 && byId.ContainsKey(Groups[0].Default)) selectedId = Groups[0].Default;
      else if (Specs.Count > 0) selectedId = Specs[0].Id;
      ImportLaunchDefaults();
      Chat = new ChatStore(this);
      managerBytes = Process.GetCurrentProcess().WorkingSet64;
    }

    public void Start()
    {
      // retry the key after the constructor: another Strata process may have held
      // the file for a moment; the auth check also reloads lazily as a last resort
      Eng.ReloadKey();
      // forwarded SSE streams hold a pool thread for minutes; keep the pool wide
      // enough that timers and CLI reads never starve on it
      ThreadPool.SetMinThreads(40, 8);
      TryBindRouter();
      if (!RouterBound) {
        LogLine("port :" + Cfg.PublicPort + " busy, observer mode (engine on :" + Cfg.PublicPort + ")");
        LogLine("start the manager with --port <free port>: the public port must be the router's, " +
          "otherwise model traffic goes straight to the foreign engine and /manager/* is unreachable");
      } else {
        LogLine("router on :" + Cfg.PublicPort + " -> engine :" + Cfg.EnginePort);
      }
      // preset validation spawns the strata CLI (up to ~15 s): run it in the
      // background so the window/API come up immediately
      ThreadPool.QueueUserWorkItem(delegate(object o) { try { ValidatePresets(); } catch { } });
      worker = new Thread(WorkerLoop);
      worker.IsBackground = true;
      worker.Start();
      StartTimers();
      // first status probe spawns the CLI: do not block startup on it
      ThreadPool.QueueUserWorkItem(delegate(object o) { try { StatusTick(); } catch { } });
      ThreadPool.QueueUserWorkItem(delegate(object o) { try { MetricsTick(); } catch { } });
      // launch cards on disk that are not in router.json yet: importing them spawns
      // the CLI per card, so keep it off the startup path (manual import stays available)
      ThreadPool.QueueUserWorkItem(delegate(object o) { try { ImportBatCards(); } catch { } });
    }

    public void Shutdown()
    {
      if (listener != null) { try { listener.Stop(); listener.Close(); } catch { } }
      StopTimers();
      // the worker may be inside a stop/start transition: wake it and give it a
      // moment to finish so closing the window does not orphan the engine
      lock (gate) { stopping = true; Monitor.PulseAll(gate); }
      Thread w = worker;
      if (w != null) { try { w.Join(5000); } catch { } }
    }

    private void TryBindRouter()
    {
        try {
        // remote clients (LAN, Tailscale) send their own Host header, which a
        // localhost-only prefix rejects with 400 before this code runs. The strong
        // wildcard covers localhost too and needs a URL ACL
        // (netsh http add urlacl url=http://+:PORT/ user=<you>); mixing it with the
        // localhost prefixes is refused, and without the ACL Start() throws, so the
        // fallback keeps the old local-only listener.
        listener = new HttpListener();
        listener.Prefixes.Add("http://+:" + Cfg.PublicPort + "/");
        bool wildcard = true;
        try {
          listener.Start();
        } catch (Exception ex) {
          wildcard = false;
          try { listener.Close(); } catch { }
          try {
            listener = new HttpListener();
            listener.Prefixes.Add("http://localhost:" + Cfg.PublicPort + "/");
            listener.Prefixes.Add("http://127.0.0.1:" + Cfg.PublicPort + "/");
            listener.Start();
          } catch (Exception ex2) {
            throw new Exception("wildcard: " + ex.Message + " | local: " + ex2.Message);
          }
        }
        RouterBound = true;
        lock (gate) { if (!wildcard) errLine = "router: localhost only (no URL ACL for http://+:" + Cfg.PublicPort + "/)"; }
        routerThread = new Thread(RouterLoop);
        routerThread.IsBackground = true;
        routerThread.Start();
      } catch (Exception e) {
        RouterBound = false;
        lock (gate) { errLine = "bind : " + e.Message; }
        try {
          File.AppendAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "bind.log"),
            DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + e + "\r\n");
        } catch { }
      }
    }

    public ProbeResult ProbeNow()
    {
      ProbeResult p = Eng.Probe(RouterBound ? Cfg.EnginePort : Cfg.PublicPort);
      if (p != null && p.Loaded) {
        // the worker owns loadedDone while it is loading/restarting: a probe of the
        // old or half-started engine must not mark another preset as loaded
        string guessed = null;
        lock (gate) {
          if (loadedDone == null && !customLoaded && activeJob == null && !stopPending)
            guessed = PresetForProbe(p);
        }
        lock (gate) {
          loadedCanonical = p.Id;
          loadedCtx = p.Context;
          loadedImage = p.Image;
          // a custom card owns the engine: its unsaved preset must not be replaced by
          // whatever model happens to share this canonical id
          if (guessed != null) loadedDone = guessed;
        }
      } else if (p != null) {
        // the process is alive but reports loaded:false: never keep painting the
        // previous model as running while the worker is about to replace it. While a
        // load is in progress the worker owns loadedDone/loadedCanonical.
        lock (gate) {
          if (activeJob == null && !stopPending && (loadedDone != null || loadedCanonical != null)) {
            loadedDone = null;
            loadedCanonical = null;
            loadedCtx = 0;
            loadedImage = false;
            customLoaded = false;
            Monitor.PulseAll(gate);
          }
        }
      }
      return p;
    }

    // Several presets share one canonical id (the 256K/512K/1M variants): match
    // the context too, otherwise the first spec always wins and the dashboard
    // reports 256K while the engine actually serves 512K.
    private string CanonicalToPreset(string canonical, int context)
    {
      Spec fallback = null;
      foreach (Spec s in Specs) {
        if (s.Canonical != canonical) continue;
        if (fallback == null) fallback = s;
        if (context > 0 && s.Context == context) return s.Preset;
      }
      return fallback != null ? fallback.Preset : "";
    }

    // which preset the loaded engine belongs to: the one the running launch
    // profile names, and only then the canonical id + context pair. Several cards
    // (V100 and 1080 Ti) share that pair, so the canonical id alone would paint
    // the wrong card as loaded.
    private string PresetForProbe(ProbeResult p)
    {
      lock (gate) {
        // only the running launch profile names the real card: `wanted` can name
        // the V100 twin while the engine still serves the 1080 Ti twin, and both
        // share the canonical id and context, so Serves() would be fooled
        if (!string.IsNullOrEmpty(runningPreset)) {
          foreach (Spec s in Specs)
            if (string.Equals(s.Preset, runningPreset, StringComparison.OrdinalIgnoreCase) && Serves(p, s))
              return s.Preset;
        }
      }
      return CanonicalToPreset(p.Id, p.Context);
    }

    // launch --status reports the profile's name; match it to a preset (or model id)
    private string ResolveRunningName(string name, string profile)
    {
      string want = name ?? "";
      if (want.Length == 0 && !string.IsNullOrEmpty(profile) && profile.StartsWith("launch-", StringComparison.OrdinalIgnoreCase))
        want = profile.Substring(7);
      if (want.Length == 0) return "";
      foreach (Spec s in Specs)
        if (string.Equals(s.Preset, want, StringComparison.OrdinalIgnoreCase)) return s.Preset;
      foreach (Spec s in Specs)
        if (string.Equals(s.Id, want, StringComparison.OrdinalIgnoreCase)) return s.Preset;
      return "";
    }

    // The 256K/512K/1M cards share one canonical engine id, so the canonical id
    // alone does not identify the loaded model: the context is part of it. Without
    // this check a request for the 512K card is forwarded to the already loaded
    // 256K engine and never triggers the swap (the harness shows 512K, the engine
    // serves 256K). A missing context (0) must not force a reload.
    internal static bool Serves(ProbeResult p, Spec spec)
    {
      if (p == null || !p.Loaded || p.Id != spec.Canonical) return false;
      if (spec.Context > 0 && p.Context > 0 && p.Context != spec.Context) return false;
      return true;
    }

    // Serves() cannot tell twins apart: V100 and 1080 Ti cards share the canonical
    // id and context (e.g. qwen4-ud-q8-256k and v100-qwen4-ud-q8-256k). A request
    // may skip the swap only when the manager's loaded preset is this very card.
    internal bool IsLoaded(ProbeResult p, Spec spec)
    {
      if (!Serves(p, spec)) return false;
      lock (gate) return string.Equals(loadedDone, spec.Preset, StringComparison.OrdinalIgnoreCase);
    }

    public Spec Find(string id)
    {
      Spec s;
      return byId.TryGetValue(id, out s) ? s : null;
    }

    public Spec Resolve(string modelId)
    {
      if (string.IsNullOrEmpty(modelId)) return Find(selectedId);
      Spec s = Find(modelId);
      if (s != null) return s;
      string pseudo;
      if (Cfg.CanonicalDefault.TryGetValue(modelId, out pseudo)) return Find(pseudo);
      foreach (Spec x in Specs) if (x.Canonical == modelId) return x;
      // fallback: the requested id matches a preset name (never the loaded model:
      // that silently served the wrong model for any unknown id)
      foreach (Spec x in Specs) if (x.Preset == modelId) return x;
      return null;
    }

    // installs/joins a job in the FIFO queue and waits for its outcome. The waiter
    // never owns `wanted`: another request arriving meanwhile is queued behind or
    // ahead of it, it does not cancel this job. The load timeout starts only when
    // the worker claims the job (LoadStartedAt), not when the request arrived.
    private WaitResult WaitForModel(Spec spec, int queueTimeoutMs, int loadTimeoutMs)
    {
      WaitResult res = new WaitResult();
      lock (gate) {
        if (stopping || stopPending) { res.Status = WaitStatus.Cancelled; return res; }
        DateTime enq = DateTime.UtcNow;
        Job job = JoinableJobLocked(spec.Preset, true);
        if (job == null) {
          job = new Job();
          job.Preset = spec.Preset;
          queue.Add(job);
          if (queue.Count > 1) LogLine("queued " + spec.Preset + " pos=" + (queue.Count - 1));
        }
        job.Waiters++;
        Monitor.PulseAll(gate);
        while (true) {
          if (job.State == "ready") { res.Status = WaitStatus.Ready; return res; }
          if (job.State == "failed") {
            job.Waiters = Math.Max(0, job.Waiters - 1);
            res.Status = WaitStatus.Failed;
            res.Error = job.Error ?? "";
            return res;
          }
          if (job.State == "cancelled" || IsJobCancelledLocked(job)) {
            job.Waiters = Math.Max(0, job.Waiters - 1);
            res.Status = WaitStatus.Cancelled;
            return res;
          }
          DateTime now = DateTime.UtcNow;
          int waitMs;
          if (job.LoadStartedAt.HasValue) {
            double elapsed = (now - job.LoadStartedAt.Value).TotalMilliseconds;
            if (loadTimeoutMs > 0 && elapsed >= loadTimeoutMs) {
              job.Waiters = Math.Max(0, job.Waiters - 1);
              res.Status = WaitStatus.LoadTimeout;
              res.Seconds = (int)(elapsed / 1000.0);
              Monitor.PulseAll(gate);
              return res;
            }
            waitMs = loadTimeoutMs > 0 ? (int)Math.Min(Math.Max(10, loadTimeoutMs - elapsed), 1000) : 1000;
          } else {
            double elapsed = (now - enq).TotalMilliseconds;
            if (queueTimeoutMs > 0 && elapsed >= queueTimeoutMs) {
              job.Waiters = Math.Max(0, job.Waiters - 1);
              if (job.Waiters == 0 && queue.Remove(job)) {
                job.State = "cancelled";
                job.Error = "queue timeout";
              }
              res.Status = WaitStatus.QueueTimeout;
              res.Seconds = (int)(elapsed / 1000.0);
              Monitor.PulseAll(gate);
              return res;
            }
            waitMs = queueTimeoutMs > 0 ? (int)Math.Min(Math.Max(10, queueTimeoutMs - elapsed), 1000) : 1000;
          }
          Monitor.Wait(gate, Math.Max(10, waitMs));
        }
      }
    }

    // a request joins the tail job only when it is the same preset and nothing else
    // is waiting behind it; requests for a different model keep FIFO order and cannot
    // starve an already queued job. A loading job can be joined only while it is the
    // sole job (nothing queued behind it).
    private Job JoinableJobLocked(string preset, bool allowActive)
    {
      if (queue.Count > 0) {
        Job last = queue[queue.Count - 1];
        if (!last.Custom && string.Equals(last.Preset, preset, StringComparison.OrdinalIgnoreCase)) return last;
        return null;
      }
      if (allowActive && activeJob != null && !activeJob.Custom && activeJob.State == "loading"
          && string.Equals(activeJob.Preset, preset, StringComparison.OrdinalIgnoreCase))
        return activeJob;
      return null;
    }

    private bool IsJobCancelledLocked(Job job)
    {
      return stopping || stopPending || job.CancelRequested || job.State == "cancelled";
    }

    // reserve an already loaded model without a job (fast path): only when nothing is
    // queued, no load is running and the live probe says this exact preset is served
    private bool TryReserveDirect(ProbeResult p, Spec spec)
    {
      lock (gate) {
        if (stopping || stopPending || activeJob != null || queue.Count != 0 || customLoaded) return false;
        if (p == null || !p.Loaded || p.Id != spec.Canonical) return false;
        if (spec.Context > 0 && p.Context > 0 && p.Context != spec.Context) return false;
        if (!string.Equals(loadedDone, spec.Preset, StringComparison.OrdinalIgnoreCase)) return false;
        forwarding++;
        lastActivity = DateTime.UtcNow.Ticks;
        return true;
      }
    }

    // manual warm-up of the loaded engine must not race a worker switch
    private bool TryReserveWarmup(string canonical)
    {
      lock (gate) {
        if (stopping || stopPending || activeJob != null || queue.Count != 0 || customLoaded) return false;
        if (string.IsNullOrEmpty(loadedDone) || !string.Equals(loadedCanonical, canonical, StringComparison.Ordinal)) return false;
        forwarding++;
        lastActivity = DateTime.UtcNow.Ticks;
        return true;
      }
    }

    private string Wanted()
    {
      lock (gate) {
        if (activeJob != null) return activeJob.Preset;
        if (queue.Count > 0) return queue[0].Preset;
        return loadedDone;
      }
    }

    // one consistent view of the engine state: every getter, the catalog and the UI
    // paint read this instead of the raw fields (those are only written under `gate`)
    public State Snapshot()
    {
      lock (gate) {
        State s = new State();
        s.Wanted = activeJob != null ? activeJob.Preset : (queue.Count > 0 ? queue[0].Preset : loadedDone);
        s.Queued = new List<string>();
        foreach (Job j in queue) s.Queued.Add(j.Preset);
        s.LoadedDone = loadedDone;
        s.LoadedCanonical = loadedCanonical;
        s.LoadedCtx = loadedCtx;
        s.LoadedImage = loadedImage;
        s.CustomLoaded = customLoaded;
        s.ErrLine = errLine;
        s.Phase = phase;
        s.PhasePreset = phasePreset;
        s.PhaseSeconds = phase.Length > 0 ? ElapsedSecondsLocked() : 0;
        s.StopPending = stopPending;
        return s;
      }
    }

    internal sealed class State
    {
      public string Wanted;
      public List<string> Queued;
      public string LoadedDone;
      public string LoadedCanonical;
      public int LoadedCtx;
      public bool LoadedImage;
      public bool CustomLoaded;
      public string ErrLine = "";
      public string Phase = "";
      public string PhasePreset = "";
      public int PhaseSeconds;
      public bool StopPending;
    }

    // caller must hold `gate`
    private void BeginPhaseLocked(string kind, string preset)
    {
      phase = kind ?? "";
      phasePreset = preset ?? "";
      phaseStarted = Environment.TickCount;
    }

    // caller must hold `gate`
    private void EndPhaseLocked()
    {
      phase = "";
      phasePreset = "";
      phaseStarted = 0;
    }

    // wrap-safe elapsed arithmetic: TickCount flips sign after ~24.9 days
    private int ElapsedSecondsLocked()
    {
      int s = unchecked(Environment.TickCount - phaseStarted) / 1000;
      return s < 0 ? 0 : s;
    }

    private enum WaitStatus { Ready, QueueTimeout, LoadTimeout, Failed, Cancelled }

    private sealed class WaitResult
    {
      public WaitStatus Status;
      public string Error = "";
      public int Seconds;
    }

    // caller must hold `gate`: publish the result to waiters. On success the waiters
    // are converted to `forwarding` reservations atomically, so the worker cannot
    // claim the next job and switch away before they enter Forward.
    private void FinishActiveJobLocked(Job job, bool ok, string error)
    {
      activeJob = null;
      active = null;
      EndPhaseLocked();
      if (ok) {
        job.State = "ready";
        job.Error = "";
        forwarding += job.Waiters;
        job.Waiters = 0;
      } else {
        job.State = "failed";
        job.Error = string.IsNullOrEmpty(error) ? "engine did not report the model loaded" : error;
      }
      Monitor.PulseAll(gate);
    }

    // caller must hold `gate`: cancel/discard the active transition
    private void ClearActiveCancelledLocked(Job job)
    {
      loadedDone = null;
      loadedCanonical = null;
      loadedCtx = 0;
      loadedImage = false;
      customLoaded = false;
      job.State = "cancelled";
      job.Error = "cancelled";
      job.CancelRequested = true;
      activeJob = null;
      active = null;
      EndPhaseLocked();
      Monitor.PulseAll(gate);
    }

    private void WorkerLoop()
    {
      while (true) {
        Job job;
        lock (gate) {
          if (stopping) return;
          while (!stopping && (queue.Count == 0 || stopPending)) Monitor.Wait(gate, 2000);
          if (stopping) return;
          job = queue[0];
          // the engine already serves this exact preset: close the job without a
          // transition. This is allowed even while other streams are forwarding.
          if (!job.Force && !job.Custom && !customLoaded &&
              string.Equals(loadedDone, job.Preset, StringComparison.OrdinalIgnoreCase)) {
            queue.RemoveAt(0);
            job.State = "ready";
            forwarding += job.Waiters;
            job.Waiters = 0;
            Monitor.PulseAll(gate);
            continue;
          }
          if (forwarding > 0) {
            if (!job.WaitLogged) {
              job.WaitLogged = true;
              LogLine("queue " + job.Preset + " waits for " + forwarding + " active request(s)");
            }
            Monitor.Wait(gate, 2000);
            continue;
          }
        }
        // one transition at a time: custom launches, idle eviction and stops queue
        // here instead of racing the stop/start below
        lock (swapGate) {
          Spec spec;
          long startGen;
          lock (gate) {
            if (stopping) return;
            if (queue.Count == 0 || stopPending || forwarding > 0) continue;
            job = queue[0];
            if (!job.Force && !job.Custom && !customLoaded &&
                string.Equals(loadedDone, job.Preset, StringComparison.OrdinalIgnoreCase)) {
              queue.RemoveAt(0);
              job.State = "ready";
              forwarding += job.Waiters;
              job.Waiters = 0;
              Monitor.PulseAll(gate);
              continue;
            }
            spec = job.Custom ? job.Spec : FindByPreset(job.Preset);
            if (spec == null) {
              queue.RemoveAt(0);
              job.State = "failed";
              job.Error = "unknown preset";
              LogLine((job.Custom ? "custom launch " : "switch ") + job.Preset + " -> fail 0s :: unknown preset");
              Monitor.PulseAll(gate);
              continue;
            }
            queue.RemoveAt(0);
            job.State = "loading";
            job.LoadStartedAt = DateTime.UtcNow;
            activeJob = job;
            active = job.Preset;
            BeginPhaseLocked("loading", job.Preset);
            startGen = Eng.StartGeneration();
          }
          ProbeResult p = ProbeNow();
          string target = job.Preset;
          bool custom = job.Custom;
          lock (gate) {
            if (IsJobCancelledLocked(job)) {
              LogLine((custom ? "custom launch " : "switch ") + target + " cancelled before start");
              ClearActiveCancelledLocked(job);
              continue;
            }
            bool already = !job.Force && !job.Custom && !customLoaded && p != null && p.Loaded &&
              Serves(p, spec) &&
              string.Equals(PresetForProbe(p), spec.Preset, StringComparison.OrdinalIgnoreCase);
            if (already) {
              loadedDone = spec.Preset;
              loadedCanonical = p.Id;
              loadedCtx = p.Context;
              loadedImage = p.Image;
              customLoaded = false;   // a real model is now accounted for by its preset
              FinishActiveJobLocked(job, true, "");
              LogLine("loaded " + target);
              continue;
            }
          }
          // p != null means the engine process is up, even when /health says it is
          // not loaded: stop it before starting, otherwise launch --restart reuses
          // the stuck process and every retry fails the same way
          if (p != null) {
            OpResult s = Eng.Stop(profileSlug);
            LogLine((custom ? "stop before custom launch: " : "stop before switch: ") + (s.Ok ? "ok" : "fail") + " " + s.Seconds + "s");
          }
          // a stop that raced us in is now done: do not start a model nobody waits for
          lock (gate) {
            if (IsJobCancelledLocked(job)) {
              LogLine((custom ? "custom launch " : "switch ") + target + " cancelled before start");
              ClearActiveCancelledLocked(job);
              continue;
            }
          }
          // a fresh engine is cold: the first request after this start warms it up
          ClearWarm();
          OpResult r = Eng.Start(spec, startGen);
          LogLine((custom ? "custom launch " : "switch ") + target + " -> " + (r.Ok ? "ready" : "fail") + " " + r.Seconds + "s" +
            (r.Ok ? "" : " :: " + r.Message));
          ProbeResult q = ProbeNow();
          lock (gate) {
            errLine = r.Ok ? "" : r.Message;
            if (IsJobCancelledLocked(job)) {
              // a stop/abort arrived while we were loading: the engine it killed may
              // be the one we just started, so keep the state empty
              LogLine((custom ? "custom launch " : "switch ") + target + " cancelled after start");
              ClearActiveCancelledLocked(job);
              continue;
            }
            bool ok = r.Ok && q != null && q.Loaded;
            loadedDone = ok ? target : null;
            loadedCanonical = q != null ? q.Id : null;
            loadedCtx = q != null ? q.Context : 0;
            loadedImage = q != null && q.Image;
            customLoaded = ok && custom && !job.SavedPreset;
            FinishActiveJobLocked(job, ok, r.Ok ? "" : r.Message);
            if (ok) LogLine("loaded " + target);
          }
          lastActivity = DateTime.UtcNow.Ticks;
        }
      }
    }

    private Spec FindByPreset(string preset)
    {
      Spec s;
      return byPreset.TryGetValue(preset, out s) ? s : null;
    }

    public void RequestModel(string id) { RequestModel(id, false); }

    // force = reload even when the engine already reports this preset as loaded
    // (used after editing its launch parameters); the job carries Force so a restart
    // never applies to the wrong model
    public void RestartModel(string id) { RequestModel(id, true); }

    // drops all queued jobs (and marks the loading job so the worker discards its
    // result when Eng.Start returns) without stopping the engine
    public bool CancelRequest()
    {
      lock (gate) {
        bool had = queue.Count > 0 || (activeJob != null && activeJob.State == "loading");
        if (queue.Count > 0) {
          foreach (Job j in queue) {
            j.State = "cancelled";
            j.Error = "cancelled";
          }
          queue.Clear();
        }
        if (activeJob != null && activeJob.State == "loading") activeJob.CancelRequested = true;
        Monitor.PulseAll(gate);
        return had;
      }
    }

    private void RequestModel(string id, bool force)
    {
      Spec s = Find(id);
      if (s == null) { LogLine("unknown model id: " + id); return; }
      selectedId = id;
      lock (gate) {
        // already serving this preset and nothing queued: starting it again is a no-op
        if (!force && activeJob == null && queue.Count == 0 && !customLoaded &&
            string.Equals(loadedDone, s.Preset, StringComparison.OrdinalIgnoreCase))
          return;
        Job job = null;
        if (queue.Count > 0) {
          Job last = queue[queue.Count - 1];
          if (!last.Custom && string.Equals(last.Preset, s.Preset, StringComparison.OrdinalIgnoreCase)) job = last;
        } else if (!force && activeJob != null && !activeJob.Custom && activeJob.State == "loading" &&
                   string.Equals(activeJob.Preset, s.Preset, StringComparison.OrdinalIgnoreCase)) {
          job = activeJob;
        }
        if (job == null) {
          job = new Job();
          job.Preset = s.Preset;
          job.Force = force;
          queue.Add(job);
          LogLine("queued " + s.Preset + " pos=" + queue.Count);
        } else if (force) {
          job.Force = true;
        }
        Monitor.PulseAll(gate);
      }
    }

    // the stop spawns the CLI and takes ~5-10 s: run it off the caller (UI) thread.
    // it is a transition like any other and queues on swapGate (StopEngineLocked's
    // contract): /manager/stop still answers 200 immediately, but the stop lands
    // after any in-flight worker/custom transition instead of racing it
    public void StopEngine()
    {
      // report the stop from the moment the API accepted it. When a model is still
      // loading, abort the launch now: waiting on swapGate made Stop sit out the
      // whole 1-4 minute load before it could even start unloading.
      bool loading;
      lock (gate) {
        if (stopPending) return;
        stopPending = true;
        loading = activeJob != null && activeJob.State == "loading";
        stopPreset = loadedDone ?? active ?? (queue.Count > 0 ? queue[0].Preset : null) ?? phasePreset ?? "";
        if (activeJob != null) activeJob.CancelRequested = true;
        if (queue.Count > 0) {
          foreach (Job j in queue) {
            j.State = "cancelled";
            j.Error = "stopped";
          }
          queue.Clear();
        }
        Monitor.PulseAll(gate);
      }
      if (loading) Eng.AbortStart();
      ThreadPool.QueueUserWorkItem(delegate(object o) {
        try { lock (swapGate) { StopEngineLocked(); } } catch { }
      });
    }

    // caller must hold swapGate (shared with IdleTick and the worker transition)
    private void StopEngineLocked()
    {
      ClearWarm();
      string unloadPreset;
      lock (gate) {
        // capture the model before the CLI clears the engine: the unloading strip
        // must keep naming what is being stopped, not show an empty "stopping …"
        unloadPreset = loadedDone ?? active ?? stopPreset ?? (queue.Count > 0 ? queue[0].Preset : null) ?? "";
        BeginPhaseLocked("unloading", unloadPreset);
        stopPending = true;
        Monitor.PulseAll(gate);
      }
      OpResult r = Eng.Stop(profileSlug);
      LogLine("stop: " + (r.Ok ? "ok" : "fail") + " " + r.Seconds + "s");
      lock (gate) {
        loadedDone = null;
        loadedCanonical = null;
        loadedCtx = 0;
        loadedImage = false;
        customLoaded = false;
        activeJob = null;
        active = null;          // we hold swapGate: no transition can run in parallel anymore
        foreach (Job j in queue) {
          j.State = "cancelled";
          j.Error = "stopped";
        }
        queue.Clear();
        EndPhaseLocked();
        stopPending = false;
        stopPreset = "";
        errLine = r.Ok ? "" : "stop: " + r.Message;
        Monitor.PulseAll(gate);
      }
      // status probe spawns the CLI (up to ~10 s): keep it off the caller thread
      ThreadPool.QueueUserWorkItem(delegate(object o) { try { StatusTick(); } catch { } });
    }

    public void RestartEngine()
    {
      State s = Snapshot();
      Spec spec = s.LoadedDone != null ? FindByPreset(s.LoadedDone) : null;
      if (spec == null) spec = Find(selectedId);
      if (spec == null) return;
      RequestModel(spec.Id, true);
    }

    public void SetIdle(bool on, int minutes)
    {
      idleEnabled = on;
      idleMinutes = minutes;
      Cfg.IdleEnabled = on;
      Cfg.IdleMinutes = minutes;
      // the runtime toggle survives a restart, and turning eviction on must not stop
      // an engine that has been idle since before it was enabled
      Touch();
      try { Loader.SaveConfig(Cfg); } catch (Exception e) { LogLine("idle settings save failed: " + e.Message); }
      LogLine("idle eviction: " + (on ? minutes + " min" : "off"));
    }

    public bool IdleOn { get { return idleEnabled; } }
    public int IdleMin { get { return idleMinutes; } }

    private bool IdleBlockedLocked()
    {
      return loadedDone == null || inFlight > 0 || forwarding > 0 || queue.Count > 0 ||
             activeJob != null || stopPending;
    }

    public void IdleTick()
    {
      if (!idleEnabled) return;
      lock (gate) { if (IdleBlockedLocked()) return; }
      // a swap in progress owns the engine: skip this tick, retry on the next
      if (!Monitor.TryEnter(swapGate)) return;
      try {
        // re-check under the locks we now hold: a request that arrived while we waited
        // for swapGate owns the engine and must not be evicted mid-prefill/mid-decode
        double idleMin;
        lock (gate) {
          if (IdleBlockedLocked()) return;
          idleMin = (DateTime.UtcNow.Ticks - lastActivity) / 600000000.0;
          if (idleMin < idleMinutes) return;
        }
        LogLine("idle eviction after " + (int)idleMin + " min");
        StopEngineLocked();
      } finally { Monitor.Exit(swapGate); }
    }

    public void Touch() { lastActivity = DateTime.UtcNow.Ticks; }

    // the router brackets every forwarded model request with these: while a request is
    // in flight the engine is working, not idle, however long a big-context prefill takes
    public void BeginRequest()
    {
      lock (gate) { inFlight++; lastActivity = DateTime.UtcNow.Ticks; }
    }

    public void EndRequest()
    {
      lock (gate) {
        if (inFlight > 0) inFlight--;
        // the idle countdown starts when the model goes idle: a request that just
        // finished a 20-minute prefill must not be evicted by the next tick
        lastActivity = DateTime.UtcNow.Ticks;
        Monitor.PulseAll(gate);
      }
    }

    // releases the engine reservation taken by TryReserveDirect/TryReserveWarmup or
    // reserved atomically when a job became ready; wakes the worker to re-check queue
    public void EndForward()
    {
      lock (gate) {
        if (forwarding > 0) forwarding--;
        lastActivity = DateTime.UtcNow.Ticks;
        Monitor.PulseAll(gate);
      }
    }

    // ---- warm-up ------------------------------------------------------------

    // runs one short chat on a freshly started engine so the expert cache and the page
    // cache are populated before the caller's real prompt goes through: the very first
    // request after a load otherwise reads experts from the files on one thread (low
    // CPU, seconds of stall) instead of hitting the caches like the later ones
    private bool EnsureWarm(string canonical)
    {
      if (!Cfg.WarmupOnLoad || string.IsNullOrEmpty(canonical)) return false;
      lock (warmGate) {
        if (warmCanonical == canonical) return true;
        // one failed warm-up (engine still busy, timeout) retries after a minute instead
        // of adding a stall to every request
        if (warmFailedFor == canonical &&
            (DateTime.UtcNow.Ticks - warmFailedAt) < 60 * TimeSpan.TicksPerSecond) return false;
        int start = Environment.TickCount;
        bool ok = SendWarmup(canonical);
        warmLastSeconds = unchecked(Environment.TickCount - start) / 1000;
        if (ok) { warmCanonical = canonical; warmFailedFor = null; }
        else { warmFailedFor = canonical; warmFailedAt = DateTime.UtcNow.Ticks; }
        LogLine("warm-up " + (ok ? "done" : "failed") + " " + warmLastSeconds + "s (" + canonical + ")");
        return ok;
      }
    }

    private bool SendWarmup(string canonical)
    {
      int port = RouterBound ? Cfg.EnginePort : Cfg.PublicPort;
      int timeoutMs = Math.Max(10, Cfg.WarmupTimeoutSeconds) * 1000;
      HttpWebRequest req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + port + "/v1/chat/completions");
      req.Method = "POST";
      req.ContentType = "application/json";
      req.Timeout = timeoutMs;
      req.ReadWriteTimeout = timeoutMs;
      req.KeepAlive = true;
      if (Eng.ApiKey != null) req.Headers["Authorization"] = "Bearer " + Eng.ApiKey;
      Dictionary<string, object> body = new Dictionary<string, object>();
      body["model"] = canonical;
      List<object> messages = new List<object>();
      Dictionary<string, object> msg = new Dictionary<string, object>();
      msg["role"] = "user";
      msg["content"] = WarmupText();
      messages.Add(msg);
      body["messages"] = messages;
      body["max_tokens"] = Cfg.WarmupMaxTokens;
      body["temperature"] = 0;
      body["stream"] = false;
      byte[] payload = Encoding.UTF8.GetBytes(Json.Ser.Serialize(body));
      try {
        req.ContentLength = payload.Length;
        using (Stream rs = req.GetRequestStream()) rs.Write(payload, 0, payload.Length);
        using (HttpWebResponse res = (HttpWebResponse)req.GetResponse()) {
          // drain the body: the engine frees the slot only after the response is done
          using (Stream st = res.GetResponseStream()) {
            byte[] buf = new byte[8192];
            while (st.Read(buf, 0, buf.Length) > 0) { }
          }
          return (int)res.StatusCode == 200;
        }
      } catch (WebException e) {
        HttpWebResponse r = e.Response as HttpWebResponse;
        if (r != null) { try { r.Close(); } catch { } }
        return false;
      } catch { return false; }
    }

    // the warm-up message: a deterministic filler of roughly `warmup_prefill_tokens`
    // tokens followed by the instruction, so the prompt path is warmed the way a real
    // request warms it (repeated identical words would route to too few experts)
    private string WarmupText()
    {
      StringBuilder sb = new StringBuilder();
      // measured on this tokenizer: the filler below runs at ~2.3 characters per token
      // (the four-digit numbers split into single digits), so the target size is scaled
      // to hit the configured prompt length instead of guessing 4 chars/token
      int want = Math.Max(0, Cfg.WarmupPrefillTokens) * 23 / 10;
      if (want > 0) {
        string[] words = { "cache", "layer", "expert", "tensor", "batch", "kernel", "token",
          "graph", "stream", "memory", "prompt", "decode", "shard", "buffer", "queue", "core" };
        for (int i = 0; sb.Length < want; i++)
          sb.Append(words[i % words.Length]).Append(' ')
            .Append(words[(i * 7 + 3) % words.Length]).Append(' ')
            .Append(1000 + (i * 37) % 9000).Append(". ");
      }
      if (!string.IsNullOrEmpty(Cfg.WarmupPrompt)) sb.Append(Cfg.WarmupPrompt);
      return sb.ToString();
    }

    // the engine that is stopping cannot stay "warm": a reload of the same model must
    // run the warm-up again
    private void ClearWarm()
    {
      lock (warmGate) { warmCanonical = null; warmLastSeconds = 0; }
    }

    public bool EngineWarm { get { lock (warmGate) return warmCanonical != null; } }
    public int WarmupSeconds { get { lock (warmGate) return warmLastSeconds; } }

    // true when the engine serves an unsaved custom card (its preset is not a model)
    public bool CustomActive { get { return Snapshot().CustomLoaded; } }

    // any engine transition: loading, unloading, or a stop waiting for the load to end
    public bool SwapRunning { get { lock (gate) return phase.Length > 0 || stopPending; } }
    // model requests being served right now: >0 keeps idle eviction away
    public int InFlight { get { lock (gate) return inFlight; } }
    // the loading preset (kept for older clients); the direction is in Phase
    public string ActivePreset { get { lock (gate) return phase == "loading" ? phasePreset : (active ?? ""); } }
    public string Phase { get { lock (gate) return phase; } }
    public string PhasePreset { get { lock (gate) return phasePreset; } }
    public int PhaseSeconds { get { lock (gate) return phase.Length > 0 ? ElapsedSecondsLocked() : 0; } }
    public bool StopPending { get { lock (gate) return stopPending; } }

    public string SelectedId { get { return selectedId; } set { selectedId = value; } }
    // state getters read the snapshot copy, never the raw fields: they are called from
    // the UI thread and the router while the worker writes them under `gate`
    public string LoadedPreset { get { State s = Snapshot(); return s.CustomLoaded ? null : s.LoadedDone; } }
    public string LoadedCanonical { get { return Snapshot().LoadedCanonical; } }
    public int LoadedContext { get { return Snapshot().LoadedCtx; } }
    public bool LoadedImage { get { return Snapshot().LoadedImage; } }
    public string ErrorLine { get { return Snapshot().ErrLine; } }
    public string ConfigProfile { get { return configProfile; } }

    // ---- launch cards -----------------------------------------------------

    // models without a `launch` list inherit the parameters of their matching
    // .bat card, so a fresh router.json keeps working exactly like the cards
    public void ImportLaunchDefaults()
    {
      int filled = 0;
      foreach (Spec s in Specs) {
        if (s.Launch != null && s.Launch.Count > 0) continue;
        string bat = LaunchSpec.FindBat(Cfg.WorkDir, s.Preset);
        if (bat == null) continue;
        try {
          LaunchSpec ls = LaunchSpec.LoadBat(bat);
          s.Launch = ls.ToArgs();
          filled++;
        } catch { }
      }
      if (filled > 0) LogLine("launch args imported from .bat: " + filled + " model(s)");
    }

    public string SaveModelLaunch(string id, List<string> launch, string name, int context)
    {
      Spec s = Find(id);
      if (s == null) return "unknown model: " + id;
      if (launch == null || launch.Count == 0) return "empty launch list";
      lock (gate) {
        // replace the list instead of mutating it in place: readers that are not under
        // `gate` (catalog JSON, card editor) may be enumerating the old instance
        s.Launch = new List<string>(launch);
        if (!string.IsNullOrEmpty(name)) s.Name = name;
        if (context > 0) s.Context = context;
        try { Loader.SaveConfig(Cfg); }
        catch (Exception e) { return "write failed: " + e.Message; }
      }
      LogLine("launch args saved: " + id);
      return "";
    }

    // ---- config hot reload ------------------------------------------------

    public List<string> ProfileNames() { return Profiles.List(Cfg); }

    public string SaveProfile(string name)
    {
      string err = Profiles.Save(Cfg, name);
      LogLine(err.Length > 0 ? err : "profile saved: " + Profiles.CleanName(name));
      return err;
    }

    public string DeleteProfile(string name)
    {
      string err = Profiles.Delete(Cfg, name);
      LogLine(err.Length > 0 ? err : "profile deleted: " + Profiles.CleanName(name));
      return err;
    }

    public string LoadProfile(string name)
    {
      // need a bound listener: observer mode would forward model rewrite against a
      // foreign engine, so only swap config when the router is ours
      if (!RouterBound) { LogLine("profile apply needs the router bound"); return "profile apply needs the router bound"; }
      string err = Profiles.Load(Cfg, Profiles.CleanName(name));
      if (err.Length > 0) { LogLine(err); return err; }
      string rc = ReloadFromDisk();
      // Profiles.Load() already wrote current_profile into router.json and ReloadFromDisk
      // read it back: only re-save when the live config disagrees with the profile name
      configProfile = Cfg.ConfigProfile;
      if (configProfile != Profiles.CleanName(name)) {
        Cfg.ConfigProfile = Profiles.CleanName(name);
        configProfile = Cfg.ConfigProfile;
        try { Loader.SaveConfig(Cfg); } catch { }
      }
      LogLine(rc.Length > 0 ? "profile apply failed: " + rc : "profile applied: " + Cfg.ConfigProfile);
      return rc;
    }

    // re-reads router.json + groups.json and applies them to the running process
    public string ReloadFromDisk()
    {
      string path = Cfg.SourcePath;
      if (path == null || path.Length == 0) return "config path unknown";
      Config nc = Loader.LoadConfig(path);
      if (nc.Error.Length > 0) { LogLine("config reload failed: " + nc.Error); return nc.Error; }
      ApplyConfig(nc);
      return "";
    }

    // swaps the live state onto a new config (listener keeps its old port binding)
    public string ApplyConfig(Config nc)
    {
      if (nc.Models == null || nc.Models.Count == 0) return "new config has no models";
      bool portChanged = nc.PublicPort != Cfg.PublicPort;
      bool enginePortChanged = nc.EnginePort != Cfg.EnginePort;
      lock (gate) {
        Cfg.EnginePort = nc.EnginePort;
        Cfg.EngineAccess = nc.EngineAccess;
        Cfg.StrataCmd = nc.StrataCmd;
        Cfg.ApiKeyFile = nc.ApiKeyFile;
        Cfg.WorkDir = nc.WorkDir;
        Cfg.SwapTimeoutSeconds = nc.SwapTimeoutSeconds;
        Cfg.ForwardTimeoutSeconds = nc.ForwardTimeoutSeconds;
        Cfg.StartReadyTimeoutSeconds = nc.StartReadyTimeoutSeconds;
        Cfg.IdleEnabled = nc.IdleEnabled;
        Cfg.IdleMinutes = nc.IdleMinutes;
        Cfg.WarmupOnLoad = nc.WarmupOnLoad;
        Cfg.WarmupMaxTokens = nc.WarmupMaxTokens;
        Cfg.WarmupPrefillTokens = nc.WarmupPrefillTokens;
        Cfg.WarmupPrompt = nc.WarmupPrompt;
        Cfg.WarmupTimeoutSeconds = nc.WarmupTimeoutSeconds;
        Cfg.StatusPollMs = nc.StatusPollMs;
        Cfg.MetricsPollMs = nc.MetricsPollMs;
        Cfg.GpuPollMs = nc.GpuPollMs;
        Cfg.ClockTask = nc.ClockTask;
        Cfg.ClockArgs = nc.ClockArgs;
        Cfg.ClockScript = nc.ClockScript;
        Cfg.DashboardUrl = nc.DashboardUrl;
        Cfg.CanonicalDefault = new Dictionary<string, string>(nc.CanonicalDefault);
        Cfg.PublicPort = nc.PublicPort;
        if (nc.GroupsFile != null && nc.GroupsFile.Length > 0) Cfg.GroupsFile = nc.GroupsFile;
        if (nc.LogFile != null && nc.LogFile.Length > 0) Cfg.LogFile = nc.LogFile;
        Specs = new List<Spec>(nc.Models);
        Cfg.Models = Specs;
        byId = new Dictionary<string, Spec>();
        byPreset = new Dictionary<string, Spec>();
        foreach (Spec s in Specs) { byId[s.Id] = s; byPreset[s.Preset] = s; }
        ImportLaunchDefaults();
        Groups = nc.LoadedGroups != null && nc.LoadedGroups.Count > 0
          ? RebindGroups(nc.LoadedGroups) : Loader.LoadGroups(Cfg);
        if (!byId.ContainsKey(selectedId)) selectedId = Specs[0].Id;
      }
      Eng.ReloadKey();
      // the poll timers were created with the old intervals and probe the old engine
      // port: rebuild them, otherwise a hot reload silently keeps polling the stale port
      StartTimers();
      LogLine("config applied: " + Specs.Count + " models, " + Groups.Count + " groups" +
        (enginePortChanged ? ", engine :" + Cfg.EnginePort : "") +
        (portChanged ? " (public port change needs restart)" : ""));
      return portChanged ? "public port change applies after restart" : "";
    }

    // group items reference Spec objects from the previous model list; rebind by id
    private List<Group> RebindGroups(List<Group> old)
    {
      List<Group> fresh = new List<Group>();
      foreach (Group g in old) {
        Group n = new Group();
        n.Name = g.Name; n.Default = g.Default;
        foreach (Spec s in g.Items) { Spec f = Find(s.Id); if (f != null) n.Items.Add(f); }
        if (n.Items.Count > 0) fresh.Add(n);
      }
      return fresh.Count > 0 ? fresh : old;
    }

    public List<string> LogTail(int n)
    {
      lock (log) {
        int from = Math.Max(0, log.Count - n);
        return new List<string>(log.GetRange(from, log.Count - from));
      }
    }

    public void LogLine(string msg)
    {
      string line = DateTime.Now.ToString("HH:mm:ss") + "  " + msg;
      lock (log) {
        log.Add(line);
        if (log.Count > 60) log.RemoveAt(0);
      }
      lock (logFileGate) {
        try {
          // the swap log is append-only: rotate it instead of growing forever.
          // One lock covers the rotate + append pair: two threads racing here
          // could move the file away under each other and lose the line.
          FileInfo fi = new FileInfo(Cfg.LogFile);
          if (fi.Exists && fi.Length > 512 * 1024) {
            string bak = Cfg.LogFile + ".1";
            if (File.Exists(bak)) File.Delete(bak);
            File.Move(Cfg.LogFile, bak);
          }
          File.AppendAllText(Cfg.LogFile, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + msg + "\n");
        } catch { }
      }
    }

    // ---- cards tab: add models, import .bat cards, custom launch -----------

    // registers a model in the live config and persists it into router.json
    // (+ the named group in groups.json); "" on success, error text otherwise
    public string AddModel(Spec s, string groupName)
    {
      if (s == null || s.Id == null || s.Id.Length == 0 || s.Preset == null || s.Preset.Length == 0 ||
          s.Canonical == null || s.Canonical.Length == 0)
        return "id, preset and canonical are required";
      lock (gate) {
        if (byId.ContainsKey(s.Id)) return "model id already exists: " + s.Id;
        Spec taken;
        if (byPreset.TryGetValue(s.Preset, out taken))
          return "preset already used by model: " + s.Preset + " (" + taken.Id + ")";
        if (s.Launch == null) s.Launch = new List<string>();
        Cfg.Models.Add(s);
        Specs.Add(s);
        byId[s.Id] = s;
        byPreset[s.Preset] = s;
        Group g = null;
        foreach (Group gr in Groups) if (gr.Name == groupName) { g = gr; break; }
        if (g == null) { g = new Group(); g.Name = groupName; Groups.Add(g); }
        g.Items.Add(s);
        try { Loader.SaveConfig(Cfg); }
        catch (Exception e) { return "write failed: " + e.Message; }
        SaveGroupsNow();
      }
      s.PresetMissing = s.Launch.Count == 0;
      LogLine("model added: " + s.Id + " (" + s.Preset + ")");
      return "";
    }

    // groups.json is normally written from Cfg.LoadedGroups; the live list may be
    // fresher (AddModel appends into Groups), so write the live one directly
    private void SaveGroupsNow()
    {
      try {
        Dictionary<string, object> d = new Dictionary<string, object>();
        d["groups"] = Loader.GroupsToData(Groups);
        Loader.WriteFileAtomic(Cfg.GroupsFile, Json.Ser.Serialize(d));
        Cfg.LoadedGroups = Groups;
      } catch { }
    }

    public static string FamilySuffix(string model)
    {
      string m = (model ?? "").ToLowerInvariant();
      if (m.StartsWith("gyro-s")) return "s";
      if (m.StartsWith("gyro-m")) return "m";
      return "";
    }

    public static string CanonicalFor(string model)
    {
      string f = FamilySuffix(model);
      return f.Length > 0 ? "qwen3.8-flash-next-gyro-gyro-" + f : "";
    }

    // removes a model from router.json + every group; "" on success
    public string DeleteModel(string id)
    {
      Spec s = Find(id);
      if (s == null) return "unknown model: " + id;
      bool wasLoaded;
      lock (gate) {
        // group lists are read by the UI and the settings dialog without a lock, so the
        // whole removal happens under `gate`
        if (Groups != null)
          foreach (Group g in Groups) g.Items.RemoveAll(delegate(Spec x) { return x == s; });
        Cfg.Models.Remove(s);
        Specs.Remove(s);
        byId.Remove(s.Id);
        byPreset.Remove(s.Preset);
        wasLoaded = loadedDone == s.Preset && !customLoaded;
        if (selectedId == s.Id) selectedId = Specs.Count > 0 ? Specs[0].Id : "";
        // a queued job for this exact preset would keep waiting for a model that no
        // longer exists: fail it now instead of letting the worker discover it later
        for (int i = queue.Count - 1; i >= 0; i--) {
          if (string.Equals(queue[i].Preset, s.Preset, StringComparison.OrdinalIgnoreCase)) {
            Job j = queue[i];
            j.State = "cancelled";
            j.Error = "model deleted";
            queue.RemoveAt(i);
          }
        }
        if (activeJob != null && string.Equals(activeJob.Preset, s.Preset, StringComparison.OrdinalIgnoreCase))
          activeJob.CancelRequested = true;
        Monitor.PulseAll(gate);
        try { Loader.SaveConfig(Cfg); }
        catch (Exception e) { return "write failed: " + e.Message; }
        SaveGroupsNow();
      }
      LogLine("model deleted: " + id);
      // the engine still serves the deleted preset: it is no longer in the catalog, so
      // hand it to a remaining model (the worker stops the old engine itself)
      if (wasLoaded && Specs.Count > 0) RequestModel(Specs[0].Id, false);
      return "";
    }

    private static int ContextTokensOf(string s)
    {
      s = (s ?? "").Trim().ToLowerInvariant();
      if (s.Length == 0) return 0;
      int mul = 1;
      if (s.EndsWith("k")) { mul = 1024; s = s.Substring(0, s.Length - 1); }
      else if (s.EndsWith("m")) { mul = 1024 * 1024; s = s.Substring(0, s.Length - 1); }
      int n;
      if (!int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out n)) return 0;
      return n * mul;
    }

    // scans good\ and good_uncensured\ for launch cards and registers every preset
    // that is not yet in router.json; returns the list of added model ids
    public List<string> ImportBatCards()
    {
      List<LaunchSpec> cards = new List<LaunchSpec>();
      foreach (string sub in new string[] { "good", "good_uncensured" }) {
        string dir = Path.Combine(Cfg.WorkDir, sub);
        if (!Directory.Exists(dir)) continue;
        string[] files;
        try { files = Directory.GetFiles(dir, "launch-*.bat"); } catch { continue; }
        Array.Sort(files, StringComparer.OrdinalIgnoreCase);
        foreach (string f in files) {
          try {
            LaunchSpec ls = LaunchSpec.LoadBat(f);
            if (ls.Preset.Length > 0) cards.Add(ls);
          } catch (Exception e) {
            LogLine("bat skip " + Path.GetFileName(f) + ": " + e.Message);
          }
        }
      }
      List<string> added = new List<string>();
      foreach (LaunchSpec ls in cards) {
        lock (gate) { if (byPreset.ContainsKey(ls.Preset)) continue; }
        Spec s = new Spec();
        s.Preset = ls.Preset;
        string id = ls.Preset.ToLowerInvariant();
        // uniqueness is keyed by preset, so the fallback id must come from this card's
        // own preset: taking it from byId could collide with another card's model id
        lock (gate) { if (byId.ContainsKey(id)) id = "bat-" + id; }
        s.Id = id;
        string canon = CanonicalFor(ls.Model);
        if (canon.Length == 0) { LogLine("bat skip " + ls.Preset + ": unknown model \"" + ls.Model + "\""); continue; }
        s.Canonical = canon;
        s.Name = CardName(ls);
        s.Context = ContextTokensOf(ls.Context);
        s.Image = ls.Vision.Length > 0 && !string.Equals(ls.Vision, "off", StringComparison.OrdinalIgnoreCase);
        s.Launch = ls.ToArgs();
        string err = AddModel(s, "Cards");
        if (err.Length == 0) added.Add(s.Id);
        else LogLine("bat import " + ls.Preset + ": " + err);
      }
      if (added.Count > 0) LogLine("bat cards imported: " + string.Join(", ", added.ToArray()));
      return added;
    }

    // a display name from the card's first rem line, trimmed to the informative part
    private static string CardName(LaunchSpec ls)
    {
      string first = ls.Comment.Replace("\r\n", "\n").Split('\n')[0].Trim();
      foreach (string stop in new string[] { ": ", " - ", " at " }) {
        int i = first.IndexOf(stop, StringComparison.Ordinal);
        if (i > 4) { first = first.Substring(0, i); break; }
      }
      if (first.Length > 60) first = first.Substring(0, 60);
      if (first.Length == 0) first = ls.Preset;
      return first;
    }

    // starts the engine with a launch card straight from the editor, without
    // saving anything: stop the loaded engine when its canonical id differs
    public void RequestCustom(LaunchSpec c)
    {
      if (c == null) return;
      Spec probeSpec = Find(selectedId);
      Spec spec = new Spec();
      spec.Id = "custom";
      spec.Preset = c.Preset.Length > 0 ? c.Preset : "custom";
      spec.Canonical = CanonicalFor(c.Model);
      if (spec.Canonical.Length == 0) spec.Canonical = probeSpec != null ? probeSpec.Canonical : "";
      if (spec.Canonical.Length == 0) { LogLine("custom launch: unknown model"); return; }
      spec.Context = ContextTokensOf(c.Context);
      spec.Image = c.Vision.Length > 0 && !string.Equals(c.Vision, "off", StringComparison.OrdinalIgnoreCase);
      spec.Launch = c.ToArgs();
      // a card without --save-preset starts an engine nothing can switch back to by
      // name, so its preset must not be advertised as a loaded model
      bool savedPreset = c.Preset.Length > 0;
      // queue the custom launch synchronously: it follows normal FIFO order and the
      // worker owns the stop/start transition under swapGate
      lock (gate) {
        Job job = new Job();
        job.Preset = spec.Preset;
        job.Force = true;
        job.Custom = true;
        job.SavedPreset = savedPreset;
        job.Spec = spec;
        queue.Add(job);
        LogLine("queued " + spec.Preset + " pos=" + queue.Count + " (custom launch)");
        Monitor.PulseAll(gate);
      }
    }
  }
}

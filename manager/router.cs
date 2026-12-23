// HTTP router on the public port: catalog, forwarding with model rewrite, manager API.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading;

namespace StrataManager
{
  internal partial class Manager
  {
    private void RouterLoop()
    {
      while (listener.IsListening) {
        HttpListenerContext ctx;
        try { ctx = listener.GetContext(); }
        catch { break; }
        ThreadPool.QueueUserWorkItem(delegate(object o) {
          try { Handle(ctx); }
          catch (Exception e) { try { WriteJson(ctx, 500, "{\"error\":{\"code\":\"manager\",\"message\":\"" + Escape(e.Message) + "\"}}"); } catch { } }
        });
      }
    }

    private void Handle(HttpListenerContext ctx)
    {
      string path = ctx.Request.Url.AbsolutePath;

      // the wildcard bind serves LAN/Tailscale too: those callers must present the
      // engine key, otherwise the card catalog and the GPU would be open to the
      // network. Loopback (the harness and the UI on this PC) keeps working as before.
      // The dashboard shell itself is static and holds no data: it is served without
      // the key so a remote browser can load it and enter the key for the API calls.
      // the shell and its view-model script are static and hold no data: a remote
      // browser loads them without the key, then enters the key for the API calls
      bool isDashboard = IsDashboardAsset(path);
      if (!isDashboard && !IPAddress.IsLoopback(ctx.Request.RemoteEndPoint.Address)) {
        // fail closed: a key file that was temporarily unreadable at startup must
        // not turn every remote data endpoint into an open one
        string key = Eng.ApiKey;
        if (string.IsNullOrEmpty(key)) {
          Eng.ReloadKey();
          key = Eng.ApiKey;
        }
        if (string.IsNullOrEmpty(key)) {
          WriteJson(ctx, 503, "{\"error\":{\"code\":\"key_unavailable\",\"message\":\"engine API key is not readable\"}}");
          return;
        }
        string auth = ctx.Request.Headers["Authorization"];
        if (auth != "Bearer " + key) {
          if (path.StartsWith("/v1/")) {
            string rm = ctx.Request.RemoteEndPoint != null ? ctx.Request.RemoteEndPoint.Address.ToString() : "?";
            LogLine("remote " + path + " from " + rm + ": " + (string.IsNullOrEmpty(auth) ? "no bearer key" : "bearer key does not match"));
          }
          WriteJson(ctx, 401, "{\"error\":{\"code\":\"unauthorized\",\"message\":\"Bearer key required for remote access\"}}");
          return;
        }
      }

      if (path == "/v1/models" && ctx.Request.HttpMethod == "GET") { WriteJson(ctx, 200, CatalogJson()); return; }
      if (path.StartsWith("/manager/")) { HandleApi(ctx, path); return; }
      if (path == "/dash" || path == "/dash/") { ServeDashboard(ctx); return; }
      if (path == "/dashboard-view.js") { ServeDashboardAsset(ctx, "dashboard-view.js", "text/javascript"); return; }
      if (path == "/harness" || path == "/harness/") { ServeDashboardAsset(ctx, "harness.html", "text/html"); return; }
      if (path == "/harness-view.js") { ServeDashboardAsset(ctx, "harness-view.js", "text/javascript"); return; }
      if (path == "/chat" || path == "/chat/") { ServeDashboardAsset(ctx, "chat.html", "text/html"); return; }
      if (path == "/chat-view.js") { ServeDashboardAsset(ctx, "chat-view.js", "text/javascript"); return; }
      if (path == "/settings" || path == "/config" || path == "/health") {
        // the engine's own settings endpoints: the dashboard edits sampling defaults
        // through them, and the engine's web UI expects them on the same origin too.
        // The engine accepts settings writes only from its own page (or trusted_origins):
        // drop the browser's Origin/Referer so the manager's proxy counts as a direct client.
        try { ctx.Request.Headers.Remove("Origin"); } catch { }
        try { ctx.Request.Headers.Remove("Referer"); } catch { }
        byte[] ep = ctx.Request.HttpMethod == "POST" ? ReadBody(ctx.Request.InputStream) : null;
        Forward(ctx, null, ep);
        return;
      }
      if (path == "/metrics" || path == "/api-monitor" || path == "/" || path == "/monitor" || path.StartsWith("/web/"))
        { Forward(ctx, null, null); return; }

      if (path.StartsWith("/v1/")) {
        // only model traffic counts as activity: the UI ticker and the metrics poller hit
        // the public port every second, which would keep idle eviction permanently awake.
        // the request stays in flight until Forward returns: a big-context prefill can
        // outlast idle_minutes, and a stop under it kills the answer
        BeginRequest();
        bool holding = false;
        try {
          byte[] body = ctx.Request.HttpMethod == "POST" ? ReadBody(ctx.Request.InputStream) : null;
          string reqModel = ExtractModel(body);
          string from = ctx.Request.RemoteEndPoint != null ? ctx.Request.RemoteEndPoint.Address.ToString() : "?";
          Spec spec = Resolve(reqModel);
          if (spec == null) {
            LogLine("request " + path + " model=" + (reqModel ?? "(none)") + " from " + from + ": unknown model");
            WriteJson(ctx, 400, "{\"error\":{\"code\":\"unknown_model\",\"message\":\"no preset for the requested model id\"}}");
            return;
          }
          SelectedId = spec.Id;
          ProbeResult p = ProbeNow();
          // fast path: already loaded, nothing queued and no transition in progress
          // (TryReserveDirect counts this request as forwarding so no switch can race it)
          if (TryReserveDirect(p, spec)) {
            holding = true;
            EnsureWarm(spec.Canonical);
            Forward(ctx, spec.Canonical, body);
            return;
          }
          LogLine("request model=" + (reqModel ?? "(none)") + " -> " + spec.Preset + " from " + from + ": switching");
          WaitResult wr = WaitForModel(spec, Cfg.QueueTimeoutSeconds * 1000, Cfg.SwapTimeoutSeconds * 1000);
          if (wr.Status != WaitStatus.Ready) {
            if (wr.Status == WaitStatus.QueueTimeout) {
              LogLine("queue timeout for " + spec.Preset + " after " + wr.Seconds + "s");
              ctx.Response.Headers["Retry-After"] = "5";
              WriteJson(ctx, 503, "{\"error\":{\"code\":\"busy\",\"message\":\"model queue wait exceeded " +
                Cfg.QueueTimeoutSeconds + " s\"}}");
            } else if (wr.Status == WaitStatus.LoadTimeout) {
              LogLine("switch did not finish for " + spec.Preset + " after " + wr.Seconds + "s");
              ctx.Response.Headers["Retry-After"] = "10";
              WriteJson(ctx, 503, "{\"error\":{\"code\":\"swap_timeout\",\"message\":\"model switch is still loading\"}}");
            } else if (wr.Status == WaitStatus.Failed) {
              LogLine("switch failed for " + spec.Preset + ": " + wr.Error);
              ctx.Response.Headers["Retry-After"] = "10";
              WriteJson(ctx, 503, "{\"error\":{\"code\":\"swap_timeout\",\"message\":\"" +
                Escape("model failed to load: " + wr.Error) + "\"}}");
            } else {
              ctx.Response.Headers["Retry-After"] = "10";
              WriteJson(ctx, 503, "{\"error\":{\"code\":\"swap_timeout\",\"message\":\"model switch cancelled\"}}");
            }
            return;
          }
          holding = true;
          EnsureWarm(spec.Canonical);
          Forward(ctx, spec.Canonical, body);
          return;
        } finally {
          if (holding) EndForward();
          EndRequest();
        }
      }

      WriteJson(ctx, 404, "{\"error\":{\"code\":\"not_found\"}}");
    }

    // Static dashboard assets are served without the engine key: a remote browser
    // must be able to load the page and its script before it can enter the key.
    // Everything with data (state, catalog, metrics) stays behind the auth check.
    internal static bool IsDashboardAsset(string path)
    {
      return path == "/dash" || path == "/dash/" || path == "/dashboard-view.js"
        || path == "/harness" || path == "/harness/" || path == "/harness-view.js"
        || path == "/chat" || path == "/chat/" || path == "/chat-view.js";
    }

    private void HandleApi(HttpListenerContext ctx, string path)
    {
      string q = ctx.Request.Url.Query;
      if (path == "/manager/state") { WriteJson(ctx, 200, StateJson()); return; }
      if (path == "/manager/harness") { WriteJson(ctx, 200, HarnessJson()); return; }
      if (path == "/manager/sampling") {
        // the dashboard's last Chat settings, kept across restarts and browsers
        string file = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "sampling.json");
        if (ctx.Request.HttpMethod == "POST") {
          byte[] body = ReadBody(ctx.Request.InputStream);
          string text = body != null && body.Length > 0 ? Encoding.UTF8.GetString(body) : "{}";
          try {
            if (Json.Parse(text) == null) throw new Exception("not a JSON object");
          } catch (Exception ex) {
            WriteJson(ctx, 400, "{\"error\":\"" + Escape(ex.Message) + "\"}");
            return;
          }
          try { File.WriteAllText(file, text); } catch (Exception ex) {
            WriteJson(ctx, 500, "{\"error\":\"" + Escape(ex.Message) + "\"}");
            return;
          }
          WriteJson(ctx, 200, "{\"ok\":true}");
          return;
        }
        string saved = "{}";
        try { if (File.Exists(file)) saved = File.ReadAllText(file); } catch { }
        if (saved == null || saved.Trim().Length == 0) saved = "{}";
        WriteJson(ctx, 200, saved);
        return;
      }
      if (path == "/manager/start") {
        string id = QueryValue(q, "model");
        if (string.IsNullOrEmpty(id)) id = SelectedId;
        RequestModel(id);
        WriteJson(ctx, 202, "{\"ok\":true,\"requested\":\"" + Escape(id) + "\"}");
        return;
      }
      if (path == "/manager/stop") { StopEngine(); WriteJson(ctx, 200, "{\"ok\":true}"); return; }
      if (path == "/manager/cancel") {
        bool had = CancelRequest();
        LogLine(had ? "swap request cancelled" : "cancel: nothing queued");
        WriteJson(ctx, 200, "{\"ok\":true,\"cancelled\":" + (had ? "true" : "false") + "}");
        return;
      }
      if (path == "/manager/restart") { RestartEngine(); WriteJson(ctx, 202, "{\"ok\":true}"); return; }
      if (path == "/manager/warmup") {
        // manual warm-up of the loaded engine (the first model request does this by
        // itself after a load); it may take a minute on a cold expert cache, so answer
        // at once and let the pool thread finish it. Reserve the engine while warming
        // so the worker does not switch models under the warm-up request.
        string canon = Snapshot().LoadedCanonical;
        if (string.IsNullOrEmpty(canon)) { WriteJson(ctx, 409, "{\"ok\":false,\"error\":\"engine not loaded\"}"); return; }
        if (!TryReserveWarmup(canon)) { WriteJson(ctx, 409, "{\"ok\":false,\"error\":\"engine is switching\"}"); return; }
        ThreadPool.QueueUserWorkItem(delegate(object o) {
          BeginRequest();
          try { EnsureWarm(canon); } catch { } finally { EndForward(); EndRequest(); }
        });
        WriteJson(ctx, 202, "{\"ok\":true,\"warmup\":\"" + Escape(canon) + "\"}");
        return;
      }
      if (path == "/manager/keep-warm") { SetIdle(ParseBool(QueryValue(q, "on"), IdleOn), IdleMin); WriteJson(ctx, 200, "{\"ok\":true}"); return; }
      if (path == "/manager/idle-minutes") {
        int n = 15;
        int.TryParse(QueryValue(q, "n"), out n);
        SetIdle(IdleOn, n);
        WriteJson(ctx, 200, "{\"ok\":true}");
        return;
      }
      if (path == "/manager/clock") {
        int code = Eng.ClockLock();
        string msg = code == 0 ? "locked" : (code == 1 ? "elevation prompt shown" : "failed");
        LogLine("clock lock: " + msg);
        WriteJson(ctx, code == 0 ? 200 : (code == 1 ? 202 : 502), "{\"ok\":" + (code >= 0) + ",\"exit\":" + code + ",\"state\":\"" + msg + "\"}");
        return;
      }
      if (path == "/manager/reload-config") {
        string err = ReloadFromDisk();
        WriteJson(ctx, err.Length > 0 ? 500 : 200,
          err.Length > 0 ? "{\"ok\":false,\"error\":\"" + Escape(err) + "\"}" : "{\"ok\":true}");
        return;
      }
      if (path == "/manager/profiles") {
        StringBuilder sb = new StringBuilder();
        sb.Append("{\"ok\":true,\"current\":\"" + Escape(configProfile) + "\",\"profiles\":[");
        List<string> names = ProfileNames();
        for (int i = 0; i < names.Count; i++) {
          if (i > 0) sb.Append(',');
          sb.Append("\"" + Escape(names[i]) + "\"");
        }
        sb.Append("]}");
        WriteJson(ctx, 200, sb.ToString());
        return;
      }
      if (path == "/manager/profile") {
        string name = Profiles.CleanName(QueryValue(q, "name"));
        if (name.Length == 0) { WriteJson(ctx, 400, "{\"ok\":false,\"error\":\"missing ?name=\"}"); return; }
        string act = QueryValue(q, "action");
        string err = act == "save" ? SaveProfile(name)
          : act == "delete" ? DeleteProfile(name)
          : LoadProfile(name);
        WriteJson(ctx, err.Length > 0 ? 500 : 200,
          err.Length > 0 ? "{\"ok\":false,\"error\":\"" + Escape(err) + "\"}" : "{\"ok\":true,\"profile\":\"" + Escape(name) + "\"}");
        return;
      }
      if (path == "/manager/model/args") {
        string id = QueryValue(q, "id");
        if (string.IsNullOrEmpty(id)) id = SelectedId;
        Spec s = Find(id);
        if (s == null) { WriteJson(ctx, 404, "{\"ok\":false,\"error\":\"unknown model\"}"); return; }
        if (ctx.Request.HttpMethod == "POST") {
          List<string> launch = new List<string>();
          string name = null;
          int ctxTokens = 0;
          try {
            string text = Encoding.UTF8.GetString(ReadBody(ctx.Request.InputStream));
            Dictionary<string, object> d = Json.Parse(text);
            foreach (object o in Json.List(Json.Get(d, "launch")))
              if (o is string && ((string)o).Length > 0) launch.Add((string)o);
            name = Json.Str(d, "name", null);
            ctxTokens = Json.Int(d, "context", 0);
          } catch (Exception e) {
            WriteJson(ctx, 400, "{\"ok\":false,\"error\":\"" + Escape(e.Message) + "\"}");
            return;
          }
          string err = SaveModelLaunch(s.Id, launch, name, ctxTokens);
          WriteJson(ctx, err.Length > 0 ? 400 : 200,
            err.Length > 0 ? "{\"ok\":false,\"error\":\"" + Escape(err) + "\"}" : "{\"ok\":true}");
          return;
        }
        WriteJson(ctx, 200, ModelArgsJson(s));
        return;
      }
      if (path == "/manager/model/plan") {
        string id = QueryValue(q, "id");
        if (string.IsNullOrEmpty(id)) id = SelectedId;
        Spec s = Find(id);
        if (s == null) { WriteJson(ctx, 404, "{\"ok\":false,\"error\":\"unknown model\"}"); return; }
        OpResult r = Eng.Plan(s);
        WriteJson(ctx, r.Ok ? 200 : 502, "{\"ok\":" + (r.Ok ? "true" : "false") +
          ",\"seconds\":" + r.Seconds + ",\"command\":\"" + Escape(Eng.BuildArgs(s, true)) +
          "\",\"result\":\"" + Escape(r.Message) + "\"}");
        return;
      }
      if (path == "/manager/chat") { WriteJson(ctx, 200, Chat.StateJson()); return; }
      if (path == "/manager/chat/send") {
        Dictionary<string, object> d = ParseChatBody(ctx);
        if (d == null) return;
        string err;
        string kind = Json.Str(d, "kind", "text");
        string id = "";
        if (kind == "image") {
          string b64 = Json.Str(d, "data", "");
          if (b64.Length > ((ChatStore.MaxImageBytes + 2) / 3) * 4 + 16) {
            WriteJson(ctx, 400, "{\"ok\":false,\"error\":\"image too large (max " +
              (ChatStore.MaxImageBytes / (1024 * 1024)) + " MB)\"}");
            return;
          }
          byte[] bytes;
          try { bytes = Convert.FromBase64String(b64); }
          catch { WriteJson(ctx, 400, "{\"ok\":false,\"error\":\"invalid base64 image\"}"); return; }
          id = Chat.SendImage(Json.Str(d, "tab", ""), bytes, Json.Str(d, "text", ""),
            Json.Str(d, "name", ""), out err);
        } else if (kind == "text" || kind.Length == 0) {
          id = Chat.Send(Json.Str(d, "tab", ""), Json.Str(d, "text", ""), out err);
        } else {
          WriteJson(ctx, 400, "{\"ok\":false,\"error\":\"unknown message kind\"}");
          return;
        }
        if (err.Length > 0) { WriteJson(ctx, 400, "{\"ok\":false,\"error\":\"" + Escape(err) + "\"}"); return; }
        WriteJson(ctx, 200, "{\"ok\":true,\"id\":\"" + Escape(id) + "\"}");
        return;
      }
      if (path == "/manager/chat/file") {
        if (ctx.Request.HttpMethod != "GET") { WriteJson(ctx, 405, "{\"ok\":false,\"error\":\"GET only\"}"); return; }
        string fpath, mime;
        long size;
        if (!Chat.FindAttachment(QueryValue(q, "id"), out fpath, out mime, out size)) {
          WriteJson(ctx, 404, "{\"ok\":false,\"error\":\"attachment not found\"}");
          return;
        }
        try {
          using (FileStream fs = new FileStream(fpath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) {
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = mime;
            ctx.Response.Headers["Cache-Control"] = "private, max-age=3600";
            ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
            ctx.Response.ContentLength64 = fs.Length;
            byte[] buf = new byte[65536];
            int n;
            while ((n = fs.Read(buf, 0, buf.Length)) > 0) ctx.Response.OutputStream.Write(buf, 0, n);
            ctx.Response.Close();
          }
        } catch (Exception) {
          try { ctx.Response.Abort(); } catch { }
        }
        return;
      }
      if (path == "/manager/chat/tab") {
        Dictionary<string, object> d = ParseChatBody(ctx);
        if (d == null) return;
        string action = Json.Str(d, "action", "");
        string err = "";
        if (action == "create") {
          string id = Chat.CreateTab(Json.Str(d, "name", ""), Json.Str(d, "peer", ""));
          WriteJson(ctx, 200, "{\"ok\":true,\"id\":\"" + Escape(id) + "\"}");
          return;
        }
        if (action == "update" || action == "delete") {
          string id = Json.Str(d, "id", "");
          string res = action == "update"
            ? Chat.UpdateTab(id, Json.Str(d, "name", ""), Json.Str(d, "peer", ""), out err)
            : Chat.DeleteTab(id, out err);
          if (err.Length > 0) { WriteJson(ctx, 400, "{\"ok\":false,\"error\":\"" + Escape(err) + "\"}"); return; }
          WriteJson(ctx, 200, "{\"ok\":true,\"id\":\"" + Escape(res) + "\"}");
          return;
        }
        WriteJson(ctx, 400, "{\"ok\":false,\"error\":\"unknown action\"}");
        return;
      }
      if (path == "/manager/chat/inbox") {
        Dictionary<string, object> d = ParseChatBody(ctx);
        if (d == null) return;
        string ip = ctx.Request.RemoteEndPoint != null ? ctx.Request.RemoteEndPoint.Address.ToString() : "";
        string kind = Json.Str(d, "kind", "");
        if (kind == "image") {
          Chat.ReceiveImage(Json.Str(d, "from", ""), Json.Str(d, "text", ""),
            (long)Json.Num(d, "ts", 0), Json.Str(d, "id", ""), ip, Json.Int(d, "port", Cfg.PublicPort),
            Json.Str(d, "name", ""), Json.Str(d, "data", ""));
          WriteJson(ctx, 200, "{\"ok\":true}");
          return;
        }
        Chat.Receive(kind, Json.Str(d, "from", ""), Json.Str(d, "text", ""),
          (long)Json.Num(d, "ts", 0), Json.Str(d, "id", ""), ip, Json.Int(d, "port", Cfg.PublicPort));
        WriteJson(ctx, 200, "{\"ok\":true}");
        return;
      }
      if (path == "/manager/chat/delete") {
        Dictionary<string, object> d = ParseChatBody(ctx);
        if (d == null) return;
        string err;
        bool ok = Chat.DeleteMessage(Json.Str(d, "tab", ""), Json.Str(d, "id", ""), out err);
        if (!ok) { WriteJson(ctx, 400, "{\"ok\":false,\"error\":\"" + Escape(err) + "\"}"); return; }
        WriteJson(ctx, 200, "{\"ok\":true}");
        return;
      }
      WriteJson(ctx, 404, "{\"error\":{\"code\":\"not_found\"}}");
    }

    private Dictionary<string, object> ParseChatBody(HttpListenerContext ctx)
    {
      string text = "";
      try {
        byte[] body = ReadBody(ctx.Request.InputStream);
        if (body != null && body.Length > 0) text = Encoding.UTF8.GetString(body);
      } catch (Exception ex) {
        WriteJson(ctx, 400, "{\"ok\":false,\"error\":\"" + Escape(ex.Message) + "\"}");
        return null;
      }
      Dictionary<string, object> d = Json.Parse(text);
      if (d == null) {
        WriteJson(ctx, 400, "{\"ok\":false,\"error\":\"invalid JSON body\"}");
        return null;
      }
      return d;
    }

    // keep-warm flag straight from the query: `?on=1`, `?on=yes`, `?on=off` all mean what
    // they say; an absent or unknown value keeps the current setting
    private static bool ParseBool(string raw, bool def)
    {
      if (string.IsNullOrEmpty(raw)) return def;
      string s = raw.Trim().ToLowerInvariant();
      if (s == "1" || s == "true" || s == "yes" || s == "on") return true;
      if (s == "0" || s == "false" || s == "no" || s == "off") return false;
      return def;
    }

    private static string QueryValue(string query, string key)
    {
      if (string.IsNullOrEmpty(query)) return null;
      foreach (string part in query.TrimStart('?').Split('&')) {
        int i = part.IndexOf('=');
        if (i < 0) continue;
        if (part.Substring(0, i) == key) return Uri.UnescapeDataString(part.Substring(i + 1));
      }
      return null;
    }

    private static byte[] ReadBody(Stream s)
    {
      MemoryStream ms = new MemoryStream();
      byte[] buf = new byte[8192];
      int n;
      while ((n = s.Read(buf, 0, buf.Length)) > 0) ms.Write(buf, 0, n);
      return ms.ToArray();
    }

    private static string ExtractModel(byte[] body)
    {
      if (body == null || body.Length == 0) return null;
      try {
        Dictionary<string, object> d = Json.Parse(Encoding.UTF8.GetString(body));
        return Json.Str(d, "model", null);
      } catch { return null; }
    }

    private static byte[] Rewrite(byte[] body, string canonical)
    {
      if (body == null || body.Length == 0) return body;
      string text = Encoding.UTF8.GetString(body);
      try {
        Dictionary<string, object> d = Json.Parse(text);
        if (d == null) return body;
        object v;
        if (!d.TryGetValue("model", out v)) return body;
        if (v as string == canonical) return body;
        d["model"] = canonical;
        return Encoding.UTF8.GetBytes(Json.Ser.Serialize(d));
      } catch {
        return Encoding.UTF8.GetBytes(Regex.Replace(text, "\"model\"\\s*:\\s*\"[^\"]*\"", "\"model\":\"" + canonical + "\""));
      }
    }

    private void Forward(HttpListenerContext ctx, string canonical, byte[] body)
    {
      int port = RouterBound ? Cfg.EnginePort : Cfg.PublicPort;
      HttpWebRequest req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + port + ctx.Request.Url.PathAndQuery);
      req.Method = ctx.Request.HttpMethod;
      // clamp to a sane range: 1 s .. 24 h; a 196K-token prefill can exceed 5 min.
      // A low value like 1 s is useful for tests and deliberately allowed.
      int timeoutSeconds = Math.Max(1, Math.Min(86400, Cfg.ForwardTimeoutSeconds));
      int timeoutMs = timeoutSeconds * 1000;
      req.Timeout = timeoutMs;
      req.ReadWriteTimeout = timeoutMs;
      req.KeepAlive = true;
      req.UserAgent = ctx.Request.UserAgent;
      foreach (string h in ctx.Request.Headers.AllKeys) {
        // Content-Type is set through req.ContentType; Host/Content-Length/Connection are
        // managed by HttpWebRequest. Authorization is kept below only if the client sent one
        if (h == "Host" || h == "Content-Length" || h == "Connection") continue;
        if (h == "Authorization") continue;
        try { req.Headers[h] = ctx.Request.Headers[h]; } catch { }
      }
      if (!string.IsNullOrEmpty(ctx.Request.ContentType)) req.ContentType = ctx.Request.ContentType;
      // a client that authenticated itself keeps its credentials; otherwise the manager's
      // engine key is injected
      string clientAuth = ctx.Request.Headers["Authorization"];
      if (!string.IsNullOrEmpty(clientAuth)) req.Headers["Authorization"] = clientAuth;
      else if (Eng.ApiKey != null) req.Headers["Authorization"] = "Bearer " + Eng.ApiKey;
      byte[] payload = canonical != null ? Rewrite(body, canonical) : body;
      if (payload != null && payload.Length > 0) {
        req.ContentLength = payload.Length;
        Stream rs = req.GetRequestStream();
        rs.Write(payload, 0, payload.Length);
        rs.Close();
      }
      HttpWebResponse res;
      try { res = (HttpWebResponse)req.GetResponse(); }
      catch (WebException e) {
        if (e.Status == WebExceptionStatus.Timeout) {
          WriteJson(ctx, 504, "{\"error\":{\"code\":\"gateway_timeout\",\"message\":\"engine did not answer in " +
            timeoutSeconds + " s\"}}");
          return;
        }
        res = e.Response as HttpWebResponse;
        if (res == null) { WriteJson(ctx, 502, "{\"error\":{\"code\":\"engine_unreachable\",\"message\":\"" + Escape(e.Message) + "\"}}"); return; }
      }
      try {
        ctx.Response.StatusCode = (int)res.StatusCode;
        ctx.Response.ContentType = res.ContentType;
        using (Stream src = res.GetResponseStream()) {
          byte[] buf = new byte[16384];
          int n;
          try {
            while ((n = src.Read(buf, 0, buf.Length)) > 0) {
              ctx.Response.OutputStream.Write(buf, 0, n);
              ctx.Response.OutputStream.Flush();
            }
          } catch (Exception) { req.Abort(); }
        }
      } finally {
        // a client that vanished mid-stream must not leak the response/stream
        try { res.Close(); } catch { }
        try { ctx.Response.Close(); } catch { }
      }
    }

    private static void WriteJson(HttpListenerContext ctx, int code, string json)
    {
      byte[] b = Encoding.UTF8.GetBytes(json);
      ctx.Response.StatusCode = code;
      ctx.Response.ContentType = "application/json";
      ctx.Response.Headers["Cache-Control"] = "no-store";
      // HttpListenerResponse.Headers rejects the restricted WWW-Authenticate
      // header; the 401 status is enough for the dashboard to show the key bar.
      ctx.Response.ContentLength64 = b.Length;
      ctx.Response.OutputStream.Write(b, 0, b.Length);
      ctx.Response.Close();
    }

    private static string Escape(string s)
    {
      if (s == null) return "";
      StringBuilder sb = new StringBuilder(s.Length + 8);
      foreach (char ch in s) {
        // control characters would break the JSON document, so escape them properly
        if (ch < ' ') {
          switch (ch) {
            case '\b': sb.Append("\\b"); break;
            case '\t': sb.Append("\\t"); break;
            case '\n': sb.Append("\\n"); break;
            case '\r': sb.Append("\\r"); break;
            case '\f': sb.Append("\\f"); break;
            default: sb.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture)); break;
          }
          continue;
        }
        if (ch == '\\' || ch == '"') sb.Append('\\');
        sb.Append(ch);
      }
      return sb.ToString();
    }

    private string ModelArgsJson(Spec s)
    {
      StringBuilder sb = new StringBuilder();
      sb.Append("{\"ok\":true,\"id\":\"" + Escape(s.Id) + "\",\"preset\":\"" + Escape(s.Preset) +
        "\",\"name\":\"" + Escape(s.Name) + "\",\"context\":" + s.Context + ",\"launch\":[");
      for (int i = 0; i < s.Launch.Count; i++) {
        if (i > 0) sb.Append(',');
        sb.Append("\"" + Escape(s.Launch[i]) + "\"");
      }
      sb.Append("],\"command\":\"" + Escape(Eng.BuildArgs(s, false)) + "\"}");
      return sb.ToString();
    }

    private string CatalogJson()
    {
      // one list and one engine snapshot for the whole response: a concurrent
      // AddModel/ApplyConfig must not throw or mix two states in one catalog
      List<Spec> specs;
      State st;
      lock (gate) {
        specs = new List<Spec>(Specs);
        st = Snapshot();
      }
      StringBuilder sb = new StringBuilder();
      sb.Append("{\"object\":\"list\",\"data\":[");
      bool first = true;
      foreach (Spec s in specs) {
        if (!first) sb.Append(',');
        first = false;
        sb.Append("{\"id\":\"" + Escape(s.Id) + "\",\"object\":\"model\",\"owned_by\":\"strata-manager\"");
        sb.Append(",\"meta\":{\"n_ctx\":" + s.Context + ",\"preset\":\"" + Escape(s.Preset) +
          "\",\"name\":\"" + Escape(s.Name) + "\"}");
        sb.Append(",\"architecture\":{\"input_modalities\":[" + (s.Image ? "\"text\",\"image\"" : "\"text\"") + "],\"output_modalities\":[\"text\"]}");
        bool loaded = !st.CustomLoaded && st.LoadedCanonical == s.Canonical && st.LoadedDone == s.Preset;
        sb.Append(",\"status\":{\"value\":\"" + (loaded ? "loaded" : "not-loaded") + "\"}");
        sb.Append('}');
      }
      sb.Append("]}");
      return sb.ToString();
    }

    // Data for the /harness page: the live groups and models plus the engine key, so the
    // page can build a ready-to-paste OpenCode provider snippet and instructions. This is
    // a data endpoint (not a static asset), so remote callers must already present the key.
    private string HarnessJson()
    {
      string key = Eng.ApiKey;
      if (string.IsNullOrEmpty(key)) { Eng.ReloadKey(); key = Eng.ApiKey; }
      StringBuilder sb = new StringBuilder();
      lock (gate) {
        sb.Append("{\"ok\":true,\"public_port\":" + Cfg.PublicPort);
        sb.Append(",\"base_url\":\"http://localhost:" + Cfg.PublicPort + "/v1\"");
        sb.Append(",\"api_key\":\"" + Escape(key ?? "") + "\"");
        sb.Append(",\"groups\":[");
        for (int i = 0; i < Groups.Count; i++) {
          Group g = Groups[i];
          if (i > 0) sb.Append(',');
          sb.Append("{\"name\":\"" + Escape(g.Name) + "\",\"default\":\"" + Escape(g.Default) + "\",\"items\":[");
          for (int j = 0; j < g.Items.Count; j++) {
            if (j > 0) sb.Append(',');
            sb.Append("\"" + Escape(g.Items[j].Id) + "\"");
          }
          sb.Append("]}");
        }
        sb.Append("],\"models\":[");
        for (int i = 0; i < Specs.Count; i++) {
          Spec s = Specs[i];
          if (i > 0) sb.Append(',');
          sb.Append("{\"id\":\"" + Escape(s.Id) + "\",\"preset\":\"" + Escape(s.Preset) +
            "\",\"canonical\":\"" + Escape(s.Canonical) + "\",\"name\":\"" + Escape(s.Name) +
            "\",\"context\":" + s.Context + ",\"image\":" + (s.Image ? "true" : "false") + "}");
        }
        sb.Append("]}");
      }
      return sb.ToString();
    }

    private string StateJson()
    {
      State st = Snapshot();
      StringBuilder sb = new StringBuilder();
      sb.Append("{\"ok\":true");
      sb.Append(",\"public_port\":" + Cfg.PublicPort + ",\"engine_port\":" + Cfg.EnginePort);
      sb.Append(",\"router\":" + (RouterBound ? "true" : "false"));
      sb.Append(",\"loaded_preset\":\"" + Escape(st.CustomLoaded ? null : st.LoadedDone) + "\"");
      sb.Append(",\"custom\":" + (st.CustomLoaded ? "true" : "false"));
      sb.Append(",\"wanted\":\"" + Escape(st.Wanted ?? "") + "\"");
      sb.Append(",\"queued\":" + (st.Queued != null ? st.Queued.Count : 0));
      sb.Append(",\"queue\":[");
      if (st.Queued != null) {
        for (int i = 0; i < st.Queued.Count; i++) {
          if (i > 0) sb.Append(',');
          sb.Append("\"" + Escape(st.Queued[i]) + "\"");
        }
      }
      sb.Append("]");
      // which preset the worker is loading right now (empty when it is idle): tells a
      // cancelled transition apart from one that is still queued
      sb.Append(",\"active\":\"" + Escape(ActivePreset) + "\"");
      // direction + age of the current transition: the UI must show a load and an
      // unload differently, and a stop can take tens of seconds
      sb.Append(",\"phase\":\"" + Escape(st.Phase) + "\"");
      sb.Append(",\"phase_preset\":\"" + Escape(st.PhasePreset) + "\"");
      sb.Append(",\"phase_seconds\":" + st.PhaseSeconds);
      sb.Append(",\"stop_pending\":" + (st.StopPending ? "true" : "false"));
      sb.Append(",\"swap_running\":" + (SwapRunning ? "true" : "false"));
      sb.Append(",\"engine_state\":\"" + Escape(EngineLiveState()) + "\"");
      sb.Append(",\"loaded_model\":\"" + Escape(st.LoadedCanonical ?? "") + "\"");
      sb.Append(",\"context\":" + st.LoadedCtx + ",\"image\":" + (st.LoadedImage ? "true" : "false"));
      sb.Append(",\"selected\":\"" + Escape(SelectedId) + "\"");
      sb.Append(",\"idle_enabled\":" + (IdleOn ? "true" : "false") + ",\"idle_minutes\":" + IdleMin);
      sb.Append(",\"inflight\":" + InFlight);
      sb.Append(",\"warm\":" + (EngineWarm ? "true" : "false") + ",\"warmup_s\":" + WarmupSeconds);
      sb.Append(",\"error\":\"" + Escape(st.ErrLine) + "\"");
      sb.Append(",\"manager_mib\":" + ManagerMib.ToString("F1", CultureInfo.InvariantCulture));
      sb.Append(",\"decode_last\":" + DecodeLast().ToString("F1", CultureInfo.InvariantCulture) + ",\"prefill_last\":" + PrefillLast().ToString("F1", CultureInfo.InvariantCulture));
      sb.Append(",\"decode_now\":" + DecodeNow().ToString("F1", CultureInfo.InvariantCulture));
      sb.Append(",\"host_pid\":" + hostPid + ",\"server_pid\":" + childPid + ",\"profile\":\"" + Escape(profileSlug) + "\"");
      sb.Append(",\"config_profile\":\"" + Escape(configProfile) + "\"");
      // hardware for the web dashboard: the engine's /metrics hardware block when it is
      // live (empty while stopped), so the page can show VRAM/RAM/GPU without its own poll
      sb.Append(",\"gpus\":[");
      List<Dictionary<string, object>> dashGpus = Gpus();
      if (dashGpus.Count == 0) {
        // the engine's current /metrics reports the card as flat hardware fields, not as
        // a "gpus" list: make the same shape the dashboard renders for either layout
        Dictionary<string, object> hw = Json.Dict(Json.Get(metrics, "hardware"));
        Dictionary<string, object> hws = Json.Dict(Json.Get(metrics, "hardware_static"));
        if (hw != null && Json.Num(hw, "gpu_mem_total", 0) > 0) {
          Dictionary<string, object> flat = new Dictionary<string, object>();
          flat["name"] = Json.Str(hws, "gpu_name", Json.Str(hw, "gpu_name", "GPU"));
          flat["index"] = 0;
          flat["mem_used"] = Json.Num(hw, "gpu_mem_used", 0);
          flat["mem_total"] = Json.Num(hw, "gpu_mem_total", 0);
          flat["util"] = Json.Num(hw, "gpu_util", 0);
          flat["temp"] = Json.Num(hw, "gpu_temp", 0);
          flat["power"] = Json.Num(hw, "gpu_power", 0);
          flat["power_limit"] = Json.Num(hw, "gpu_power_limit", 0);
          flat["pcie_gen"] = Json.Num(hw, "gpu_pcie_gen", 0);
          flat["pcie_gen_max"] = Json.Num(hw, "gpu_pcie_gen_max", 0);
          flat["pcie_width"] = Json.Num(hw, "gpu_pcie_width", 0);
          flat["pcie_rx_mb"] = Json.Num(hw, "gpu_pcie_rx_mb", 0);
          dashGpus.Add(flat);
        }
      }
      for (int i = 0; i < dashGpus.Count; i++) {
        Dictionary<string, object> g = dashGpus[i];
        if (i > 0) sb.Append(',');
        sb.Append("{\"name\":\"" + Escape(Json.Str(g, "name", "gpu")) + "\"");
        sb.Append(",\"index\":" + Json.Int(g, "index", i));
        sb.Append(",\"mem_used\":" + Json.Num(g, "mem_used", 0).ToString("F0", CultureInfo.InvariantCulture));
        sb.Append(",\"mem_total\":" + Json.Num(g, "mem_total", 0).ToString("F0", CultureInfo.InvariantCulture));
        sb.Append(",\"util\":" + Json.Num(g, "util", 0).ToString("F1", CultureInfo.InvariantCulture));
        sb.Append(",\"temp\":" + Json.Num(g, "temp", 0).ToString("F1", CultureInfo.InvariantCulture));
        sb.Append(",\"power\":" + Json.Num(g, "power", 0).ToString("F1", CultureInfo.InvariantCulture));
        sb.Append(",\"power_limit\":" + Json.Num(g, "power_limit", 0).ToString("F0", CultureInfo.InvariantCulture));
        sb.Append(",\"pcie_gen\":" + Json.Int(g, "pcie_gen", 0));
        sb.Append(",\"pcie_gen_max\":" + Json.Int(g, "pcie_gen_max", 0));
        sb.Append(",\"pcie_width\":" + Json.Int(g, "pcie_width", 0));
        sb.Append(",\"pcie_rx_mb\":" + Json.Num(g, "pcie_rx_mb", 0).ToString("F1", CultureInfo.InvariantCulture));
        sb.Append('}');
      }
      sb.Append(']');
      sb.Append(",\"ram_used\":" + RamUsed().ToString("F0", CultureInfo.InvariantCulture));
      sb.Append(",\"ram_total\":" + RamTotal().ToString("F0", CultureInfo.InvariantCulture));
      sb.Append(",\"cpu\":" + CpuPct().ToString("F1", CultureInfo.InvariantCulture));
      double? cpuTemp, cpuPower;
      string cpuTempSource, cpuTempError, cpuPowerSource;
      ReadCpuState(out cpuTemp, out cpuTempSource, out cpuTempError, out cpuPower, out cpuPowerSource);
      sb.Append(",\"cpu_temp\":" + (cpuTemp.HasValue ? cpuTemp.Value.ToString("F1", CultureInfo.InvariantCulture) : "null"));
      sb.Append(",\"cpu_temp_source\":\"" + Escape(cpuTempSource) + "\"");
      sb.Append(",\"cpu_temp_error\":\"" + Escape(cpuTempError) + "\"");
      sb.Append(",\"cpu_power\":" + (cpuPower.HasValue ? cpuPower.Value.ToString("F1", CultureInfo.InvariantCulture) : "null"));
      sb.Append(",\"cpu_power_source\":\"" + Escape(cpuPowerSource) + "\"");
      sb.Append(",\"log\":[");
      List<string> tail = LogTail(6);
      for (int i = 0; i < tail.Count; i++) { if (i > 0) sb.Append(','); sb.Append("\"" + Escape(tail[i]) + "\""); }
      sb.Append("]}");
      return sb.ToString();
    }

    // CPU temperature and package power come from the StrataCpuTemp service (LocalSystem):
    // it reads LHM/PawnIO and writes %ProgramData%\Strata\cpu-temp.json every 2 s. A file
    // older than 15 s is ignored so a dead service cannot leave stale values on screen.
    private static void ReadCpuState(out double? temp, out string source, out string error, out double? power, out string powerSource)
    {
      temp = null;
      source = "";
      error = "";
      power = null;
      powerSource = "";
      try {
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Strata", "cpu-temp.json");
        if (!File.Exists(path)) { error = "cpu-temp service not installed"; return; }
        string text;
        using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (StreamReader sr = new StreamReader(fs, Encoding.UTF8)) text = sr.ReadToEnd();
        Dictionary<string, object> d = Json.Parse(text);
        if (d == null) { error = "bad cpu-temp.json"; return; }
        long ts = (long)Json.Num(d, "ts", 0);
        long now = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
        if (ts <= 0 || now - ts > 15) { error = "cpu-temp service is stale"; return; }
        source = Json.Str(d, "source", "");
        powerSource = Json.Str(d, "power_source", "");
        if (!Json.Bool(d, "ok", false)) { error = Json.Str(d, "error", "cpu temp unavailable"); return; }
        object tv = Json.Get(d, "temp_c");
        if (tv != null) {
          double v;
          if (double.TryParse(Convert.ToString(tv, CultureInfo.InvariantCulture), NumberStyles.Any, CultureInfo.InvariantCulture, out v)) temp = v;
          else error = "bad temp_c in cpu-temp.json";
        } else error = "no temp_c in cpu-temp.json";
        object pv = Json.Get(d, "power_w");
        if (pv != null) {
          double p;
          if (double.TryParse(Convert.ToString(pv, CultureInfo.InvariantCulture), NumberStyles.Any, CultureInfo.InvariantCulture, out p) && p > 0) power = p;
        }
      } catch (Exception ex) {
        error = ex.Message;
      }
    }

    private void ServeDashboard(HttpListenerContext ctx)
    {
      ServeDashboardAsset(ctx, "dashboard.html", "text/html");
    }

    private void ServeDashboardAsset(HttpListenerContext ctx, string name, string contentType)
    {
      string file = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, name);
      if (!File.Exists(file)) {
        WriteJson(ctx, 404, "{\"error\":\"" + Escape(name + " not found") + "\"}");
        return;
      }
      try {
        byte[] bytes = File.ReadAllBytes(file);
        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = contentType + "; charset=utf-8";
        ctx.Response.Headers["Cache-Control"] = "no-store";
        ctx.Response.ContentLength64 = bytes.Length;
        ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
        ctx.Response.Close();
      } catch (Exception ex) {
        try { WriteJson(ctx, 500, "{\"error\":\"" + Escape(ex.Message) + "\"}"); } catch { }
      }
    }
  }
}

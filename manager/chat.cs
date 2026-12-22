// Chat between computers: tabs and messages persisted in chat.json, exposed via
// /manager/chat* and used by both the WinForms Chat tab and the /chat web page.
// A tab may carry a peer address (ip, ip:port or http://...): outgoing messages are
// POSTed to that manager's /manager/chat/inbox (Bearer engine key), and incoming
// messages land in a tab keyed by the sender's machine name / address.
// Image messages keep their bytes in chat-files/<random>.<ext> next to chat.json;
// only metadata goes into chat.json and the state JSON.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;

namespace StrataManager
{
  internal sealed class ChatMsg
  {
    public string Id = "";
    public string From = "";
    public string Text = "";
    public string Status = "";
    public string Kind = "text";
    public string File = "";
    public string Mime = "";
    public string Name = "";
    public long Size;
    public long Ts;
    public bool Out;
    public ChatMsg Clone()
    {
      ChatMsg m = new ChatMsg();
      m.Id = Id; m.From = From; m.Text = Text; m.Status = Status;
      m.Kind = Kind; m.File = File; m.Mime = Mime; m.Name = Name; m.Size = Size;
      m.Ts = Ts; m.Out = Out;
      return m;
    }
  }

  internal sealed class ChatTab
  {
    public string Id = "";
    public string Name = "";
    public string Peer = "";
    public List<ChatMsg> Messages = new List<ChatMsg>();
    public ChatTab Clone()
    {
      ChatTab t = new ChatTab();
      t.Id = Id; t.Name = Name; t.Peer = Peer;
      foreach (ChatMsg m in Messages) t.Messages.Add(m.Clone());
      return t;
    }
  }

  internal sealed class ChatStore
  {
    private const int MaxMessages = 500;
    public const int MaxText = 64000;
    public const int MaxImageBytes = 10 * 1024 * 1024;
    private readonly object gate = new object();
    private readonly Manager mgr;
    private readonly string file;
    private readonly string attDir;
    private readonly string meName;
    private readonly List<ChatTab> tabs = new List<ChatTab>();
    private long rev;
    private int idSeq;

    public string Me { get { return meName; } }
    public long Rev { get { lock (gate) return rev; } }
    public string FilePath { get { return file; } }

    public ChatStore(Manager m)
    {
      mgr = m;
      meName = Environment.MachineName;
      string dir = m.Cfg.ManagerDir;
      if (string.IsNullOrEmpty(dir)) dir = AppDomain.CurrentDomain.BaseDirectory;
      file = Path.Combine(dir, "chat.json");
      attDir = Path.Combine(dir, "chat-files");
      Load();
      PruneOrphans();
    }

    // ---------- persistence --------------------------------------------------

    private void Load()
    {
      try {
        if (File.Exists(file)) {
          Dictionary<string, object> root = Json.Parse(File.ReadAllText(file, Encoding.UTF8));
          foreach (object o in Json.List(Json.Get(root, "tabs"))) {
            Dictionary<string, object> td = Json.Dict(o);
            if (td == null) continue;
            ChatTab t = new ChatTab();
            t.Id = Json.Str(td, "id", "");
            t.Name = Json.Str(td, "name", "");
            t.Peer = Json.Str(td, "peer", "");
            if (t.Id.Length == 0) t.Id = NextId();
            if (t.Name.Length == 0) t.Name = "Чат";
            foreach (object mo in Json.List(Json.Get(td, "messages"))) {
              Dictionary<string, object> md = Json.Dict(mo);
              if (md == null) continue;
              ChatMsg msg = new ChatMsg();
              msg.Id = Json.Str(md, "id", "");
              msg.From = Json.Str(md, "from", "");
              msg.Text = Json.Str(md, "text", "");
              msg.Status = Json.Str(md, "status", "");
              msg.Kind = Json.Str(md, "kind", "text");
              if (msg.Kind.Length == 0) msg.Kind = "text";
              msg.File = Json.Str(md, "file", "");
              msg.Mime = Json.Str(md, "mime", "");
              msg.Name = Json.Str(md, "name", "");
              msg.Size = (long)Json.Num(md, "size", 0);
              msg.Ts = (long)Json.Num(md, "ts", 0);
              msg.Out = Json.Bool(md, "out", false);
              if (msg.Id.Length == 0) msg.Id = NextId();
              // a message still marked "sending" when the manager died will never finish
              if (msg.Status == "sending") msg.Status = "failed: manager restarted";
              if (msg.Kind == "image") {
                string fn = SafeAttName(msg.File);
                if (fn.Length == 0 || !File.Exists(Path.Combine(attDir, fn))) msg.File = "";
                else msg.File = fn;
              }
              t.Messages.Add(msg);
            }
            // ids of loaded tabs must not collide with freshly generated ones
            if (t.Id.StartsWith("t") && t.Id.Length > 1) {
              int n;
              if (int.TryParse(t.Id.Substring(1), out n) && n > idSeq) idSeq = n;
            }
            tabs.Add(t);
          }
        }
      } catch (Exception ex) {
        try { mgr.LogLine("chat: load failed: " + ex.Message); } catch { }
      }
      if (tabs.Count == 0) {
        ChatTab t = new ChatTab();
        t.Id = NextId();
        t.Name = "Общий";
        tabs.Add(t);
        rev++;
        SaveLocked();
      }
    }

    // removes image files no message points at (crashes, interrupted deletes, .tmp)
    private void PruneOrphans()
    {
      try {
        if (!Directory.Exists(attDir)) return;
        HashSet<string> keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        lock (gate) {
          foreach (ChatTab t in tabs)
            foreach (ChatMsg m in t.Messages)
              if (m.Kind == "image" && m.File.Length > 0) keep.Add(m.File);
        }
        foreach (string f in Directory.GetFiles(attDir)) {
          string n = Path.GetFileName(f);
          if (!keep.Contains(n)) {
            try { File.Delete(f); } catch { }
          }
        }
      } catch (Exception ex) {
        try { mgr.LogLine("chat: prune failed: " + ex.Message); } catch { }
      }
    }

    private void SaveLocked()
    {
      try {
        Dictionary<string, object> root = new Dictionary<string, object>();
        List<object> arr = new List<object>();
        foreach (ChatTab t in tabs) {
          Dictionary<string, object> td = new Dictionary<string, object>();
          td["id"] = t.Id; td["name"] = t.Name; td["peer"] = t.Peer;
          List<object> msgs = new List<object>();
          foreach (ChatMsg m in t.Messages) {
            Dictionary<string, object> md = new Dictionary<string, object>();
            md["id"] = m.Id; md["from"] = m.From; md["text"] = m.Text;
            md["status"] = m.Status; md["ts"] = m.Ts; md["out"] = m.Out;
            md["kind"] = m.Kind.Length > 0 ? m.Kind : "text";
            if (m.Kind == "image") {
              md["file"] = m.File; md["mime"] = m.Mime; md["name"] = m.Name; md["size"] = m.Size;
            }
            msgs.Add(md);
          }
          td["messages"] = msgs;
          arr.Add(td);
        }
        root["tabs"] = arr;
        Loader.WriteFileAtomic(file, Json.Ser.Serialize(root));
      } catch (Exception ex) {
        try { mgr.LogLine("chat: save failed: " + ex.Message); } catch { }
      }
    }

    private string NextId()
    {
      idSeq++;
      return "t" + idSeq.ToString(CultureInfo.InvariantCulture) + "-" +
        Guid.NewGuid().ToString("N").Substring(0, 6);
    }

    // ---------- state for the UI / API --------------------------------------

    public List<ChatTab> Snapshot()
    {
      lock (gate) {
        List<ChatTab> res = new List<ChatTab>();
        foreach (ChatTab t in tabs) res.Add(t.Clone());
        return res;
      }
    }

    public string StateJson()
    {
      lock (gate) {
        Dictionary<string, object> root = new Dictionary<string, object>();
        root["ok"] = true;
        root["me"] = meName;
        root["rev"] = rev;
        List<object> arr = new List<object>();
        foreach (ChatTab t in tabs) {
          Dictionary<string, object> td = new Dictionary<string, object>();
          td["id"] = t.Id; td["name"] = t.Name; td["peer"] = t.Peer;
          List<object> msgs = new List<object>();
          foreach (ChatMsg m in t.Messages) {
            Dictionary<string, object> md = new Dictionary<string, object>();
            md["id"] = m.Id; md["from"] = m.From; md["text"] = m.Text;
            md["status"] = m.Status; md["ts"] = m.Ts; md["out"] = m.Out;
            md["kind"] = m.Kind.Length > 0 ? m.Kind : "text";
            if (m.Kind == "image") {
              md["mime"] = m.Mime; md["name"] = m.Name; md["size"] = m.Size;
              md["has_file"] = m.File.Length > 0;
            }
            msgs.Add(md);
          }
          td["messages"] = msgs;
          arr.Add(td);
        }
        root["tabs"] = arr;
        return Json.Ser.Serialize(root);
      }
    }

    // ---------- tabs ---------------------------------------------------------

    public string CreateTab(string name, string peer)
    {
      lock (gate) {
        ChatTab t = new ChatTab();
        t.Id = NextId();
        t.Name = (name ?? "").Trim();
        if (t.Name.Length == 0) t.Name = "Чат";
        t.Peer = NormalizePeer(peer);
        tabs.Add(t);
        rev++;
        SaveLocked();
        return t.Id;
      }
    }

    public string UpdateTab(string id, string name, string peer, out string error)
    {
      error = "";
      lock (gate) {
        ChatTab t = FindLocked(id);
        if (t == null) { error = "unknown chat tab"; return ""; }
        string n = (name ?? "").Trim();
        if (n.Length == 0) n = "Чат";
        t.Name = n;
        t.Peer = NormalizePeer(peer);
        rev++;
        SaveLocked();
        return t.Id;
      }
    }

    // removes the tab locally and tells the peer (when set) to remove its copy too
    public string DeleteTab(string id, out string error)
    {
      error = "";
      string peer;
      List<ChatMsg> gone = new List<ChatMsg>();
      lock (gate) {
        ChatTab t = FindLocked(id);
        if (t == null) { error = "unknown chat tab"; return ""; }
        peer = t.Peer;
        gone.AddRange(t.Messages);
        tabs.Remove(t);
        rev++;
        SaveLocked();
      }
      foreach (ChatMsg m in gone) DeleteAttachment(m);
      if (peer.Length > 0) {
        ThreadPool.QueueUserWorkItem(delegate(object o) { SendControl(peer, "tab_delete", id); });
      }
      return id;
    }

    // removes one message locally and tells the peer to drop the same message id
    public bool DeleteMessage(string tabId, string msgId, out string error)
    {
      error = "";
      string peer = "";
      bool removed = false;
      ChatMsg gone = null;
      lock (gate) {
        ChatTab t = FindLocked(tabId);
        if (t == null) { error = "unknown chat tab"; return false; }
        for (int i = 0; i < t.Messages.Count; i++) {
          if (t.Messages[i].Id != msgId) continue;
          gone = t.Messages[i];
          t.Messages.RemoveAt(i);
          peer = t.Peer;
          removed = true;
          break;
        }
        if (!removed) { error = "unknown message"; return false; }
        rev++;
        SaveLocked();
      }
      if (gone != null) DeleteAttachment(gone);
      if (peer.Length > 0) {
        ThreadPool.QueueUserWorkItem(delegate(object o) { SendControl(peer, "msg_delete", msgId); });
      }
      return true;
    }

    // ---------- sending ------------------------------------------------------

    // returns the new message id, or "" with error set
    public string Send(string tabId, string text, out string error)
    {
      error = "";
      string body = text == null ? "" : text.Trim();
      if (body.Length == 0) { error = "empty message"; return ""; }
      if (body.Length > MaxText) { error = "message too long (max " + MaxText + " chars)"; return ""; }
      string peer, id, from;
      long ts;
      lock (gate) {
        ChatTab t = FindLocked(tabId);
        if (t == null) { error = "unknown chat tab"; return ""; }
        if (t.Peer.Length > 0 && BuildPeerUrl(t.Peer) == null) { error = "bad peer address: " + t.Peer; return ""; }
        ChatMsg m = new ChatMsg();
        m.Id = Guid.NewGuid().ToString("N");
        m.From = meName;
        m.Text = body;
        m.Ts = Now();
        m.Out = true;
        m.Status = t.Peer.Length > 0 ? "sending" : "";
        t.Messages.Add(m);
        TrimLocked(t);
        rev++;
        SaveLocked();
        id = m.Id; peer = t.Peer; from = m.From; ts = m.Ts;
      }
      if (peer.Length > 0) {
        string tab = tabId;
        ThreadPool.QueueUserWorkItem(delegate(object o) { Deliver(tab, id, peer, from, body, ts); });
      }
      return id;
    }

    // stores a PNG/JPEG/GIF/WebP/BMP image as an image message; text is an optional caption
    public string SendImage(string tabId, byte[] data, string text, string name, out string error)
    {
      error = "";
      if (data == null || data.Length == 0) { error = "empty image"; return ""; }
      if (data.Length > MaxImageBytes) { error = "image too large (max " + (MaxImageBytes / (1024 * 1024)) + " MB)"; return ""; }
      string ext, mime;
      if (!DetectImage(data, out ext, out mime)) { error = "unsupported image format (PNG, JPEG, GIF, WebP, BMP)"; return ""; }
      string caption = text == null ? "" : text.Trim();
      if (caption.Length > MaxText) caption = caption.Substring(0, MaxText);
      string peer, id, from, who, stored, shown;
      long ts;
      lock (gate) {
        ChatTab t = FindLocked(tabId);
        if (t == null) { error = "unknown chat tab"; return ""; }
        if (t.Peer.Length > 0 && BuildPeerUrl(t.Peer) == null) { error = "bad peer address: " + t.Peer; return ""; }
        try { stored = SaveBytesLocked(data, ext); }
        catch (Exception ex) { error = "cannot store image: " + ex.Message; return ""; }
        shown = CleanDisplayName(name, "clipboard." + ext);
        ChatMsg m = new ChatMsg();
        m.Id = Guid.NewGuid().ToString("N");
        m.From = meName;
        m.Text = caption;
        m.Kind = "image";
        m.File = stored;
        m.Mime = mime;
        m.Name = shown;
        m.Size = data.Length;
        m.Ts = Now();
        m.Out = true;
        m.Status = t.Peer.Length > 0 ? "sending" : "";
        t.Messages.Add(m);
        TrimLocked(t);
        rev++;
        SaveLocked();
        id = m.Id; peer = t.Peer; from = m.From; ts = m.Ts; who = m.Name;
      }
      if (peer.Length > 0) {
        string tab = tabId;
        byte[] copy = data;
        ThreadPool.QueueUserWorkItem(delegate(object o) { DeliverImage(tab, id, peer, from, caption, ts, who, copy); });
      }
      return id;
    }

    private void Deliver(string tabId, string msgId, string peer, string from, string text, long ts)
    {
      string url = BuildPeerUrl(peer);
      if (url == null) { SetStatus(tabId, msgId, "failed: bad peer address"); return; }
      Dictionary<string, object> payload = new Dictionary<string, object>();
      payload["id"] = msgId;
      payload["from"] = from;
      payload["text"] = text;
      payload["ts"] = ts;
      payload["port"] = mgr.Cfg.PublicPort;
      string err;
      if (PostInbox(url, payload, 15000, out err)) {
        SetStatus(tabId, msgId, "sent");
      } else {
        SetStatus(tabId, msgId, "failed: " + err);
        try { mgr.LogLine("chat: send to " + peer + " failed: " + err); } catch { }
      }
    }

    private void DeliverImage(string tabId, string msgId, string peer, string from, string text, long ts, string name, byte[] data)
    {
      string url = BuildPeerUrl(peer);
      if (url == null) { SetStatus(tabId, msgId, "failed: bad peer address"); return; }
      Dictionary<string, object> payload = new Dictionary<string, object>();
      payload["id"] = msgId;
      payload["from"] = from;
      payload["text"] = text;
      payload["ts"] = ts;
      payload["port"] = mgr.Cfg.PublicPort;
      payload["kind"] = "image";
      payload["name"] = name;
      payload["data"] = Convert.ToBase64String(data);
      string err;
      // base64 adds a third to the payload and slow links (Tailscale) need more than 15 s
      if (PostInbox(url, payload, 60000, out err)) {
        SetStatus(tabId, msgId, "sent");
      } else {
        SetStatus(tabId, msgId, "failed: " + err);
        try { mgr.LogLine("chat: send image to " + peer + " failed: " + err); } catch { }
      }
    }

    // service message to the peer manager: kind "tab_delete" or "msg_delete"
    private void SendControl(string peer, string kind, string id)
    {
      string url = BuildPeerUrl(peer);
      if (url == null) {
        try { mgr.LogLine("chat: " + kind + " to " + peer + " failed: bad peer address"); } catch { }
        return;
      }
      Dictionary<string, object> payload = new Dictionary<string, object>();
      payload["kind"] = kind;
      payload["id"] = id ?? "";
      payload["from"] = meName;
      payload["port"] = mgr.Cfg.PublicPort;
      string err;
      if (!PostInbox(url, payload, 15000, out err)) {
        try { mgr.LogLine("chat: " + kind + " to " + peer + " failed: " + err); } catch { }
      }
    }

    private bool PostInbox(string url, Dictionary<string, object> payload, int timeoutMs, out string error)
    {
      error = "";
      try {
        byte[] bytes = Encoding.UTF8.GetBytes(Json.Ser.Serialize(payload));
        HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
        req.Method = "POST";
        req.ContentType = "application/json; charset=utf-8";
        req.Timeout = timeoutMs;
        req.ReadWriteTimeout = timeoutMs;
        req.KeepAlive = false;
        string key = mgr.Eng.ApiKey;
        if (string.IsNullOrEmpty(key)) { mgr.Eng.ReloadKey(); key = mgr.Eng.ApiKey; }
        if (!string.IsNullOrEmpty(key)) req.Headers["Authorization"] = "Bearer " + key;
        req.ContentLength = bytes.Length;
        using (Stream rs = req.GetRequestStream()) rs.Write(bytes, 0, bytes.Length);
        using (HttpWebResponse res = (HttpWebResponse)req.GetResponse()) {
          int code = (int)res.StatusCode;
          if (code < 200 || code >= 300) { error = "HTTP " + code; return false; }
          return true;
        }
      } catch (WebException ex) {
        HttpWebResponse r = ex.Response as HttpWebResponse;
        error = r != null ? "HTTP " + (int)r.StatusCode : ex.Message;
        if (r != null) { try { r.Close(); } catch { } }
        return false;
      } catch (Exception ex) {
        error = ex.Message;
        return false;
      }
    }

    private void SetStatus(string tabId, string msgId, string status)
    {
      lock (gate) {
        ChatTab t = FindLocked(tabId);
        if (t == null) return;
        foreach (ChatMsg m in t.Messages) {
          if (m.Id == msgId) {
            if (m.Status == status) return;
            m.Status = status;
            rev++;
            SaveLocked();
            return;
          }
        }
      }
    }

    // ---------- receiving ----------------------------------------------------

    // incoming text message or service command from another manager's /manager/chat/inbox
    public void Receive(string kind, string from, string text, long ts, string id, string remoteIp, int remotePort)
    {
      if (kind == "tab_delete") { ReceiveTabDelete(from, remoteIp, remotePort); return; }
      if (kind == "msg_delete") { ReceiveMsgDelete(id); return; }
      string body = text == null ? "" : text.Trim();
      if (body.Length == 0) return;
      if (body.Length > MaxText) body = body.Substring(0, MaxText);
      string sender = (from ?? "").Trim();
      if (sender.Length == 0) sender = string.IsNullOrEmpty(remoteIp) ? "remote" : remoteIp;
      lock (gate) {
        if (!string.IsNullOrEmpty(id) && MsgIdExistsLocked(id)) return; // retry of a stored message
        ChatTab target = InboxTabLocked(sender, remoteIp, remotePort);
        ChatMsg m = new ChatMsg();
        m.Id = string.IsNullOrEmpty(id) ? Guid.NewGuid().ToString("N") : id;
        m.From = sender;
        m.Text = body;
        m.Ts = ts > 0 ? ts : Now();
        m.Out = false;
        m.Status = "";
        target.Messages.Add(m);
        TrimLocked(target);
        rev++;
        SaveLocked();
      }
      try { mgr.LogLine("chat: message from " + sender); } catch { }
    }

    // incoming image message: base64 bytes in the JSON payload, stored locally as a file
    public void ReceiveImage(string from, string text, long ts, string id, string remoteIp, int remotePort, string name, string data)
    {
      string b64 = data ?? "";
      if (b64.Length == 0) return;
      if (b64.Length > ((MaxImageBytes + 2) / 3) * 4 + 16) {
        try { mgr.LogLine("chat: image from " + (from ?? "?") + " rejected: too large"); } catch { }
        return;
      }
      byte[] bytes;
      try { bytes = Convert.FromBase64String(b64); }
      catch {
        try { mgr.LogLine("chat: image from " + (from ?? "?") + " rejected: bad base64"); } catch { }
        return;
      }
      if (bytes.Length == 0 || bytes.Length > MaxImageBytes) return;
      string ext, mime;
      if (!DetectImage(bytes, out ext, out mime)) {
        try { mgr.LogLine("chat: image from " + (from ?? "?") + " rejected: unsupported format"); } catch { }
        return;
      }
      string body = text == null ? "" : text.Trim();
      if (body.Length > MaxText) body = body.Substring(0, MaxText);
      string sender = (from ?? "").Trim();
      if (sender.Length == 0) sender = string.IsNullOrEmpty(remoteIp) ? "remote" : remoteIp;
      lock (gate) {
        if (!string.IsNullOrEmpty(id) && MsgIdExistsLocked(id)) return;
        string stored;
        try { stored = SaveBytesLocked(bytes, ext); }
        catch (Exception ex) {
          try { mgr.LogLine("chat: image store failed: " + ex.Message); } catch { }
          return;
        }
        ChatTab target = InboxTabLocked(sender, remoteIp, remotePort);
        ChatMsg m = new ChatMsg();
        m.Id = string.IsNullOrEmpty(id) ? Guid.NewGuid().ToString("N") : id;
        m.From = sender;
        m.Text = body;
        m.Kind = "image";
        m.File = stored;
        m.Mime = mime;
        m.Name = CleanDisplayName(name, "clipboard." + ext);
        m.Size = bytes.Length;
        m.Ts = ts > 0 ? ts : Now();
        m.Out = false;
        m.Status = "";
        target.Messages.Add(m);
        TrimLocked(target);
        rev++;
        SaveLocked();
      }
      try { mgr.LogLine("chat: image from " + sender + " (" + bytes.Length + " bytes)"); } catch { }
    }

    // shared inbox-tab lookup for incoming text and image messages
    private ChatTab InboxTabLocked(string sender, string remoteIp, int remotePort)
    {
      ChatTab target = null;
      if (!string.IsNullOrEmpty(remoteIp)) {
        foreach (ChatTab t in tabs) {
          if (t.Peer.Length > 0 && HostOf(t.Peer) == remoteIp.ToLowerInvariant()) { target = t; break; }
        }
      }
      if (target == null) {
        foreach (ChatTab t in tabs) {
          if (string.Equals(t.Name, sender, StringComparison.OrdinalIgnoreCase)) { target = t; break; }
        }
      }
      if (target == null) {
        target = new ChatTab();
        target.Id = NextId();
        target.Name = sender;
        int port = remotePort > 0 ? remotePort : mgr.Cfg.PublicPort;
        target.Peer = string.IsNullOrEmpty(remoteIp) ? "" : remoteIp + ":" + port.ToString(CultureInfo.InvariantCulture);
        tabs.Add(target);
      } else if (target.Peer.Length == 0 && !string.IsNullOrEmpty(remoteIp)) {
        int port = remotePort > 0 ? remotePort : mgr.Cfg.PublicPort;
        target.Peer = remoteIp + ":" + port.ToString(CultureInfo.InvariantCulture);
      }
      return target;
    }

    private bool MsgIdExistsLocked(string id)
    {
      foreach (ChatTab t in tabs)
        foreach (ChatMsg m in t.Messages)
          if (m.Id == id) return true;
      return false;
    }

    // peer asked to remove the tab that talks to it (never notifies back)
    private void ReceiveTabDelete(string from, string remoteIp, int remotePort)
    {
      string sender = (from ?? "").Trim();
      string ip = (remoteIp ?? "").ToLowerInvariant();
      int port = remotePort > 0 ? remotePort : mgr.Cfg.PublicPort;
      bool removed = false;
      List<ChatMsg> gone = new List<ChatMsg>();
      lock (gate) {
        List<ChatTab> drop = new List<ChatTab>();
        foreach (ChatTab t in tabs) {
          if (t.Peer.Length == 0) continue;
          if (HostOf(t.Peer) != ip) continue;
          if (PeerPortOf(t.Peer, mgr.Cfg.PublicPort) != port) continue;
          drop.Add(t);
        }
        if (drop.Count == 0 && sender.Length > 0) {
          // address changed since the tab was created: fall back to the sender's name
          foreach (ChatTab t in tabs) {
            if (t.Peer.Length > 0 && string.Equals(t.Name, sender, StringComparison.OrdinalIgnoreCase)) drop.Add(t);
          }
        }
        foreach (ChatTab t in drop) {
          gone.AddRange(t.Messages);
          tabs.Remove(t);
          removed = true;
        }
        if (removed) { rev++; SaveLocked(); }
      }
      if (removed) {
        foreach (ChatMsg m in gone) DeleteAttachment(m);
        try { mgr.LogLine("chat: tab removed by " + sender); } catch { }
      }
    }

    // peer asked to remove one message (message ids are shared by both sides)
    private void ReceiveMsgDelete(string msgId)
    {
      if (string.IsNullOrEmpty(msgId)) return;
      bool removed = false;
      ChatMsg gone = null;
      lock (gate) {
        foreach (ChatTab t in tabs) {
          for (int i = 0; i < t.Messages.Count; i++) {
            if (t.Messages[i].Id != msgId) continue;
            gone = t.Messages[i];
            t.Messages.RemoveAt(i);
            removed = true;
            break;
          }
          if (removed) break;
        }
        if (removed) { rev++; SaveLocked(); }
      }
      if (gone != null) DeleteAttachment(gone);
      if (removed) { try { mgr.LogLine("chat: message " + msgId + " removed by peer"); } catch { } }
    }

    // ---------- attachments --------------------------------------------------

    // finds the image file of a message for GET /manager/chat/file
    public bool FindAttachment(string msgId, out string path, out string mime, out long size)
    {
      path = ""; mime = ""; size = 0;
      if (string.IsNullOrEmpty(msgId)) return false;
      lock (gate) {
        foreach (ChatTab t in tabs) {
          foreach (ChatMsg m in t.Messages) {
            if (m.Id != msgId || m.Kind != "image" || m.File.Length == 0) continue;
            string fn = SafeAttName(m.File);
            if (fn.Length == 0) continue;
            string p = Path.Combine(attDir, fn);
            try {
              if (!File.Exists(p)) continue;
              path = p;
              mime = m.Mime.Length > 0 ? m.Mime : "application/octet-stream";
              size = new FileInfo(p).Length;
              return true;
            } catch { return false; }
          }
        }
      }
      return false;
    }

    private string SaveBytesLocked(byte[] data, string ext)
    {
      try { Directory.CreateDirectory(attDir); } catch { }
      string fn = Guid.NewGuid().ToString("N") + "." + ext;
      string tmp = Path.Combine(attDir, fn + ".tmp");
      string dst = Path.Combine(attDir, fn);
      try {
        File.WriteAllBytes(tmp, data);
        if (File.Exists(dst)) File.Delete(dst);
        File.Move(tmp, dst);
      } catch {
        try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        throw;
      }
      return fn;
    }

    // never join an unchecked name from disk or the wire with attDir
    private static string SafeAttName(string name)
    {
      string n = (name ?? "").Trim();
      if (n.Length == 0 || n.Length > 80) return "";
      if (n == "." || n == ".." || n.IndexOf("..", StringComparison.Ordinal) >= 0) return "";
      if (n != Path.GetFileName(n)) return "";
      if (n.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return "";
      return n;
    }

    private void DeleteAttachment(ChatMsg m)
    {
      if (m == null || m.Kind != "image" || m.File.Length == 0) return;
      string fn = SafeAttName(m.File);
      if (fn.Length == 0) return;
      try { File.Delete(Path.Combine(attDir, fn)); } catch { }
    }

    private void TrimLocked(ChatTab t)
    {
      while (t.Messages.Count > MaxMessages) {
        ChatMsg old = t.Messages[0];
        t.Messages.RemoveAt(0);
        DeleteAttachment(old);
      }
    }

    private static bool DetectImage(byte[] b, out string ext, out string mime)
    {
      ext = ""; mime = "";
      if (b == null) return false;
      if (b.Length >= 8 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47 &&
          b[4] == 0x0D && b[5] == 0x0A && b[6] == 0x1A && b[7] == 0x0A) {
        ext = "png"; mime = "image/png"; return true;
      }
      if (b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) {
        ext = "jpg"; mime = "image/jpeg"; return true;
      }
      if (b.Length >= 6 && b[0] == 'G' && b[1] == 'I' && b[2] == 'F' && b[3] == '8' &&
          (b[4] == '7' || b[4] == '9') && b[5] == 'a') {
        ext = "gif"; mime = "image/gif"; return true;
      }
      if (b.Length >= 12 && b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F' &&
          b[8] == 'W' && b[9] == 'E' && b[10] == 'B' && b[11] == 'P') {
        ext = "webp"; mime = "image/webp"; return true;
      }
      if (b.Length >= 2 && b[0] == 'B' && b[1] == 'M') {
        ext = "bmp"; mime = "image/bmp"; return true;
      }
      return false;
    }

    private static string CleanDisplayName(string name, string fallback)
    {
      string n = name ?? "";
      int slash = Math.Max(n.LastIndexOf('/'), n.LastIndexOf('\\'));
      if (slash >= 0) n = n.Substring(slash + 1);
      StringBuilder sb = new StringBuilder();
      foreach (char ch in n) {
        if (char.IsControl(ch)) continue;
        if (ch == '"' || ch == '<' || ch == '>' || ch == '|' || ch == ':' || ch == '*' || ch == '?') continue;
        sb.Append(ch);
        if (sb.Length >= 80) break;
      }
      n = sb.ToString().Trim();
      if (n.Length == 0) n = fallback;
      return n;
    }

    // ---------- helpers ------------------------------------------------------

    private ChatTab FindLocked(string id)
    {
      foreach (ChatTab t in tabs) if (t.Id == id) return t;
      return null;
    }

    private static long Now()
    {
      return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
    }

    internal static string NormalizePeer(string peer)
    {
      string p = (peer ?? "").Trim();
      if (p.EndsWith("/")) p = p.TrimEnd('/');
      return p;
    }

    internal static string HostOf(string peer)
    {
      string p = (peer ?? "").Trim();
      int scheme = p.IndexOf("://");
      if (scheme >= 0) p = p.Substring(scheme + 3);
      int slash = p.IndexOf('/');
      if (slash >= 0) p = p.Substring(0, slash);
      int colon = p.LastIndexOf(':');
      if (colon >= 0) p = p.Substring(0, colon);
      return p.ToLowerInvariant();
    }

    internal static int PeerPortOf(string peer, int defaultPort)
    {
      string p = (peer ?? "").Trim();
      int scheme = p.IndexOf("://");
      if (scheme >= 0) p = p.Substring(scheme + 3);
      int slash = p.IndexOf('/');
      if (slash >= 0) p = p.Substring(0, slash);
      int colon = p.LastIndexOf(':');
      if (colon >= 0) {
        int port;
        if (int.TryParse(p.Substring(colon + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out port) && port > 0)
          return port;
      }
      return defaultPort;
    }

    private string BuildPeerUrl(string peer)
    {
      string p = NormalizePeer(peer);
      if (p.Length == 0) return null;
      foreach (char ch in p) if (char.IsWhiteSpace(ch) || ch == '"' || ch == '\\') return null;
      string scheme = "http://";
      if (p.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) { scheme = "https://"; p = p.Substring(8); }
      else if (p.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) { p = p.Substring(7); }
      int slash = p.IndexOf('/');
      if (slash >= 0) p = p.Substring(0, slash);
      if (p.Length == 0) return null;
      string host = HostOf(p);
      if (host.Length == 0) return null;
      // bare ip/hostname gets the manager's public port
      if (p.IndexOf(':') < 0) p = p + ":" + mgr.Cfg.PublicPort.ToString(CultureInfo.InvariantCulture);
      return scheme + p + "/manager/chat/inbox";
    }
  }
}

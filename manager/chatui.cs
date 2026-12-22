// Chat tab for the main window: one tab per conversation, messages persisted by
// ChatStore. Enter sends, Shift+Enter adds a line; polling picks up remote messages.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Forms;

namespace StrataManager
{
  internal sealed class ChatPanel : UserControl
  {
    private static readonly Color Bg = Color.FromArgb(18, 18, 26);
    private static readonly Color Card = Color.FromArgb(27, 27, 36);
    private static readonly Color Border = Color.FromArgb(42, 42, 54);
    private static readonly Color Fg = Color.FromArgb(232, 234, 242);
    private static readonly Color Muted = Color.FromArgb(138, 143, 163);
    private static readonly Color Accent = Color.FromArgb(46, 204, 113);
    private static readonly Color Warn = Color.FromArgb(226, 166, 69);
    private static readonly Color Err = Color.FromArgb(228, 101, 90);
    private static readonly Color Blue = Color.FromArgb(74, 163, 255);

    private sealed class MsgRange
    {
      public int Start;
      public int End;
      public string Id = "";
      public string Text = "";
      public string Kind = "text";
    }

    private sealed class PageControls
    {
      public TabPage Page;
      public RichTextBox View;
      public TextBox Input;
      public string LastText = "";
      public List<MsgRange> Ranges = new List<MsgRange>();
      public string MenuMsgId = "";
      public string MenuText = "";
      public string MenuKind = "";
    }

    private readonly Manager mgr;
    private readonly ToolTip tips = new ToolTip();
    private readonly TabControl tabs = new TabControl();
    private readonly TextBox tbName = new TextBox();
    private readonly TextBox tbPeer = new TextBox();
    private readonly Label lblStatus = new Label();
    private readonly Timer poll = new Timer();
    private readonly Dictionary<string, PageControls> pages = new Dictionary<string, PageControls>();
    private string signature = "";
    private string currentId = "";
    private long shownRev = -1;
    private bool updating;

    public ChatPanel(Manager m)
    {
      mgr = m;
      BackColor = Bg;
      ForeColor = Fg;
      Font = new Font("Segoe UI", 8.5f);

      FlowLayoutPanel bar = new FlowLayoutPanel();
      bar.Dock = DockStyle.Top;
      bar.Height = 34;
      bar.WrapContents = false;
      bar.BackColor = Bg;
      bar.Padding = new Padding(6, 4, 4, 2);
      bar.Controls.Add(Btn("+ Новый чат", 104, Accent, delegate { DoNew(); }));
      bar.Controls.Add(Btn("Удалить", 74, Err, delegate { DoDelete(); }));

      Label lName = new Label();
      lName.Text = "Имя:";
      lName.ForeColor = Muted;
      lName.AutoSize = true;
      lName.Margin = new Padding(8, 8, 2, 0);
      bar.Controls.Add(lName);

      tbName.Width = 130;
      tbName.BackColor = Card;
      tbName.ForeColor = Fg;
      tbName.BorderStyle = BorderStyle.FixedSingle;
      tbName.Margin = new Padding(2, 6, 4, 0);
      bar.Controls.Add(tbName);

      Label lPeer = new Label();
      lPeer.Text = "ПК (IP[:порт], пусто = локально):";
      lPeer.ForeColor = Muted;
      lPeer.AutoSize = true;
      lPeer.Margin = new Padding(4, 8, 2, 0);
      bar.Controls.Add(lPeer);

      tbPeer.Width = 160;
      tbPeer.BackColor = Card;
      tbPeer.ForeColor = Fg;
      tbPeer.BorderStyle = BorderStyle.FixedSingle;
      tbPeer.Margin = new Padding(2, 6, 4, 0);
      bar.Controls.Add(tbPeer);
      bar.Controls.Add(Btn("Сохранить", 84, Fg, delegate { DoSave(); }));

      tabs.Dock = DockStyle.Fill;
      tabs.BackColor = Bg;
      tabs.ForeColor = Fg;
      tabs.Padding = new Point(14, 4);
      tabs.SelectedIndexChanged += delegate(object s, EventArgs e) { OnTabChanged(); };

      lblStatus.Dock = DockStyle.Bottom;
      lblStatus.Height = 18;
      lblStatus.ForeColor = Muted;
      lblStatus.TextAlign = ContentAlignment.MiddleLeft;
      lblStatus.Padding = new Padding(8, 0, 0, 0);

      Controls.Add(tabs);
      Controls.Add(lblStatus);
      Controls.Add(bar);

      poll.Interval = 700;
      poll.Tick += delegate(object s, EventArgs e) {
        if (mgr.Chat.Rev != shownRev) RefreshChat();
      };
      poll.Start();
      Disposed += delegate(object s, EventArgs e) { try { poll.Stop(); poll.Dispose(); } catch { } };

      RefreshChat();
    }

    private static Button Btn(string text, int width, Color fore, EventHandler onClick)
    {
      Button b = new Button();
      b.Text = text;
      b.Width = width;
      b.Height = 26;
      b.FlatStyle = FlatStyle.Flat;
      b.FlatAppearance.BorderColor = Border;
      b.BackColor = Color.FromArgb(34, 34, 46);
      b.ForeColor = fore;
      b.FlatAppearance.MouseOverBackColor = Color.FromArgb(46, 46, 62);
      b.Click += onClick;
      return b;
    }

    // ---------- actions ------------------------------------------------------

    private void DoNew()
    {
      int n = mgr.Chat.Snapshot().Count + 1;
      string id = "";
      string name = "Чат " + n.ToString(CultureInfo.InvariantCulture);
      while (true) {
        bool taken = false;
        foreach (ChatTab t in mgr.Chat.Snapshot())
          if (string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)) taken = true;
        if (!taken) break;
        n++;
        name = "Чат " + n.ToString(CultureInfo.InvariantCulture);
      }
      id = mgr.Chat.CreateTab(name, "");
      currentId = id;
      signature = "";
      shownRev = -1;
      lblStatus.ForeColor = Muted;
      lblStatus.Text = "Создан " + name;
      RefreshChat();
      tbName.Focus();
      tbName.SelectAll();
    }

    private void DoDelete()
    {
      if (currentId.Length == 0) return;
      string name = tbName.Text.Trim();
      if (MessageBox.Show("Удалить чат \"" + name + "\" вместе с сообщениями?", "Strata Chat",
          MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
      string err;
      mgr.Chat.DeleteTab(currentId, out err);
      currentId = "";
      signature = "";
      shownRev = -1;
      if (err.Length > 0) SetStatus(err, Err); else SetStatus("Удалён", Muted);
      RefreshChat();
    }

    private void DoSave()
    {
      if (currentId.Length == 0) return;
      string err;
      mgr.Chat.UpdateTab(currentId, tbName.Text, tbPeer.Text, out err);
      if (err.Length > 0) { SetStatus(err, Err); return; }
      signature = "";
      shownRev = -1;
      SetStatus("Сохранено", Muted);
      RefreshChat();
    }

    private void SendFrom(PageControls pc)
    {
      string id = pc.Page.Tag as string;
      if (string.IsNullOrEmpty(id)) return;
      string text = pc.Input.Text;
      if (text.Trim().Length == 0) return;
      string err;
      mgr.Chat.Send(id, text, out err);
      if (err.Length > 0) { SetStatus(err, Err); return; }
      pc.Input.Text = "";
      SetStatus("Отправлено", Muted);
      shownRev = -1;
      RefreshChat();
    }

    private void SetStatus(string text, Color color)
    {
      lblStatus.Text = text;
      lblStatus.ForeColor = color;
    }

    private void CopyMessage(PageControls pc)
    {
      if (pc.MenuKind == "image") { CopyMessageImage(pc); return; }
      string text = pc.View.SelectedText;
      if (string.IsNullOrEmpty(text)) text = pc.MenuText;
      if (string.IsNullOrEmpty(text)) return;
      try { Clipboard.SetText(text); SetStatus("Скопировано", Muted); }
      catch (Exception ex) { SetStatus("Не удалось скопировать: " + ex.Message, Err); }
    }

    // ---------- clipboard ----------------------------------------------------

    private void SendFromClipboard(PageControls pc)
    {
      string id = pc.Page.Tag as string;
      if (string.IsNullOrEmpty(id)) return;
      try {
        bool forceImage = (Control.ModifierKeys & Keys.Shift) == Keys.Shift;
        bool hasImage = Clipboard.ContainsImage();
        bool hasText = Clipboard.ContainsText();
        if (hasImage && (forceImage || !hasText)) {
          Image img = GetClipboardImage();
          if (img == null) { SetStatus("В буфере нет картинки", Muted); return; }
          byte[] png;
          using (img)
          using (MemoryStream ms = new MemoryStream()) {
            img.Save(ms, ImageFormat.Png);
            png = ms.ToArray();
          }
          string err;
          mgr.Chat.SendImage(id, png, "", "clipboard.png", out err);
          if (err.Length > 0) { SetStatus(err, Err); return; }
          SetStatus("Изображение отправлено", Muted);
          shownRev = -1;
          RefreshChat();
        } else if (hasText) {
          string text = GetClipboardText();
          if (string.IsNullOrEmpty(text) || text.Trim().Length == 0) { SetStatus("В буфере пустой текст", Muted); return; }
          string err;
          mgr.Chat.Send(id, text, out err);
          if (err.Length > 0) { SetStatus(err, Err); return; }
          SetStatus("Текст отправлен", Muted);
          shownRev = -1;
          RefreshChat();
        } else {
          SetStatus("В буфере нет текста или картинки", Muted);
        }
      } catch (Exception ex) {
        SetStatus("Буфер обмена недоступен: " + ex.Message, Err);
      }
    }

    private static string GetClipboardText()
    {
      for (int i = 0; i < 5; i++) {
        try {
          if (!Clipboard.ContainsText()) return "";
          return Clipboard.GetText();
        } catch (System.Runtime.InteropServices.ExternalException) {
          System.Threading.Thread.Sleep(80);
        }
      }
      throw new Exception("буфер занят другим приложением");
    }

    private static Image GetClipboardImage()
    {
      for (int i = 0; i < 5; i++) {
        try {
          if (!Clipboard.ContainsImage()) return null;
          Image img = Clipboard.GetImage();
          if (img == null) return null;
          // own copy: the clipboard image may change/dispose as soon as another app copies
          Bitmap copy = new Bitmap(img);
          img.Dispose();
          return copy;
        } catch (System.Runtime.InteropServices.ExternalException) {
          System.Threading.Thread.Sleep(80);
        }
      }
      throw new Exception("буфер занят другим приложением");
    }

    private void CopyMessageImage(PageControls pc)
    {
      string path, mime;
      long size;
      if (!mgr.Chat.FindAttachment(pc.MenuMsgId, out path, out mime, out size)) {
        SetStatus("Файл изображения недоступен на этом менеджере", Err);
        return;
      }
      try {
        byte[] bytes = File.ReadAllBytes(path);
        using (MemoryStream ms = new MemoryStream(bytes))
        using (MemoryStream png = new MemoryStream(bytes))
        using (Image src = Image.FromStream(ms)) {
          Bitmap bmp = new Bitmap(src);
          DataObject data = new DataObject();
          data.SetData(DataFormats.Bitmap, true, bmp);
          data.SetData("PNG", false, png);
          try {
            Clipboard.SetDataObject(data, true, 5, 100);
            SetStatus("Изображение скопировано в буфер", Muted);
          } finally {
            bmp.Dispose();
          }
        }
      } catch (Exception ex) {
        SetStatus("Не удалось скопировать изображение: " + ex.Message, Err);
      }
    }

    private void ShowImagePreview(string msgId)
    {
      string path, mime;
      long size;
      if (!mgr.Chat.FindAttachment(msgId, out path, out mime, out size)) {
        SetStatus("Файл изображения недоступен на этом менеджере", Err);
        return;
      }
      try {
        Bitmap bmp;
        using (MemoryStream ms = new MemoryStream(File.ReadAllBytes(path)))
        using (Image src = Image.FromStream(ms)) {
          bmp = new Bitmap(src);
        }
        Form f = new Form();
        f.Text = "Изображение из чата";
        f.BackColor = Bg;
        f.ForeColor = Fg;
        f.StartPosition = FormStartPosition.CenterParent;
        f.ClientSize = new Size(Math.Min(Math.Max(bmp.Width, 320), 1000),
          Math.Min(Math.Max(bmp.Height, 240), 760));
        PictureBox pb = new PictureBox();
        pb.Dock = DockStyle.Fill;
        pb.SizeMode = PictureBoxSizeMode.Zoom;
        pb.BackColor = Card;
        pb.Image = bmp;
        f.Controls.Add(pb);
        f.FormClosed += delegate { pb.Image = null; bmp.Dispose(); };
        f.Show(this);
      } catch (Exception ex) {
        SetStatus("Не удалось открыть изображение: " + ex.Message, Err);
      }
    }

    private void DeleteMessage(PageControls pc)
    {
      string msgId = pc.MenuMsgId;
      string tabId = pc.Page.Tag as string;
      if (msgId.Length == 0 || string.IsNullOrEmpty(tabId)) return;
      ChatTab tab = null;
      foreach (ChatTab t in mgr.Chat.Snapshot()) if (t.Id == tabId) { tab = t; break; }
      string note = tab != null && tab.Peer.Length > 0
        ? "\nВкладка связана с другим ПК — сообщение удалится и там." : "";
      if (MessageBox.Show("Удалить это сообщение?" + note, "Strata Chat",
          MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
      string err;
      if (!mgr.Chat.DeleteMessage(tabId, msgId, out err)) { SetStatus(err, Err); return; }
      SetStatus("Сообщение удалено", Muted);
      shownRev = -1;
      RefreshChat();
    }

    // ---------- rendering ----------------------------------------------------

    private void OnTabChanged()
    {
      if (updating) return;
      if (tabs.SelectedTab == null) { currentId = ""; return; }
      currentId = tabs.SelectedTab.Tag as string;
      LoadFields();
      PageControls pc;
      if (pages.TryGetValue(currentId, out pc)) {
        ScrollToEnd(pc.View);
        pc.Input.Focus();
      }
    }

    private void LoadFields()
    {
      foreach (ChatTab t in mgr.Chat.Snapshot()) {
        if (t.Id != currentId) continue;
        tbName.Text = t.Name;
        tbPeer.Text = t.Peer;
        return;
      }
      tbName.Text = "";
      tbPeer.Text = "";
    }

    private void RefreshChat()
    {
      long rev = mgr.Chat.Rev;
      List<ChatTab> snap = mgr.Chat.Snapshot();
      StringBuilder sigBuilder = new StringBuilder();
      foreach (ChatTab t in snap) sigBuilder.Append(t.Id).Append('\u0001').Append(t.Name).Append('\u0001').Append(t.Peer).Append('\u0002');
      string newSig = sigBuilder.ToString();
      bool hadFocus = ContainsFocus;
      updating = true;
      if (newSig != signature) {
        RebuildTabs(snap);
        signature = newSig;
        LoadFields();
      }
      foreach (ChatTab t in snap) {
        PageControls pc;
        if (pages.TryGetValue(t.Id, out pc)) UpdatePage(pc, t);
      }
      updating = false;
      shownRev = rev;
      // restore focus to the input after rebuilding pages, but only if the user was here
      if (hadFocus && tabs.SelectedTab != null && !tbName.Focused && !tbPeer.Focused) {
        PageControls pc;
        if (pages.TryGetValue(currentId, out pc) && !pc.Input.Focused) pc.Input.Focus();
      }
    }

    private void RebuildTabs(List<ChatTab> snap)
    {
      tabs.SuspendLayout();
      try {
        tabs.TabPages.Clear();
        pages.Clear();
        foreach (ChatTab t in snap) {
          TabPage page = new TabPage();
          page.BackColor = Bg;
          page.Tag = t.Id;
          page.Padding = new Padding(2);
          string title = t.Name;
          if (t.Peer.Length > 0) {
            string host = ChatStore.HostOf(t.Peer);
            title += "  -> " + (host.Length > 0 ? host : t.Peer);
          }
          page.Text = title;

          RichTextBox view = new RichTextBox();
          view.Dock = DockStyle.Fill;
          view.ReadOnly = true;
          view.BackColor = Card;
          view.ForeColor = Fg;
          view.BorderStyle = BorderStyle.None;
          view.Font = new Font("Segoe UI", 9.5f);
          view.DetectUrls = false;
          view.HideSelection = false;
          view.WordWrap = true;

          Panel bottom = new Panel();
          bottom.Dock = DockStyle.Bottom;
          bottom.Height = 68;
          bottom.BackColor = Bg;
          bottom.Padding = new Padding(6, 4, 6, 6);

          TextBox input = new TextBox();
          input.Multiline = true;
          input.AcceptsReturn = true;
          input.ScrollBars = ScrollBars.Vertical;
          input.Dock = DockStyle.Fill;
          input.BackColor = Color.FromArgb(14, 14, 20);
          input.ForeColor = Fg;
          input.BorderStyle = BorderStyle.FixedSingle;
          input.Font = new Font("Segoe UI", 9.5f);

          PageControls pc = new PageControls();
          pc.Page = page;
          pc.View = view;
          pc.Input = input;

          Panel actions = new Panel();
          actions.Dock = DockStyle.Right;
          actions.Width = 104;
          actions.BackColor = Bg;
          Button send = Btn("Отправить", 104, Accent, delegate { SendFrom(pc); });
          send.SetBounds(0, 0, 104, 26);
          Button fromBuf = Btn("Из буфера", 104, Blue, delegate { SendFromClipboard(pc); });
          fromBuf.SetBounds(0, 28, 104, 26);
          tips.SetToolTip(fromBuf, "Отправить текст или картинку из буфера обмена.\nЕсли в буфере и текст, и картинка — удерживайте Shift для картинки.");
          actions.Controls.Add(send);
          actions.Controls.Add(fromBuf);

          input.KeyDown += delegate(object s, KeyEventArgs e) {
            if (e.KeyCode == Keys.Enter && !e.Shift) {
              e.SuppressKeyPress = true;
              SendFrom(pc);
            }
          };

          ContextMenuStrip menu = new ContextMenuStrip();
          ToolStripMenuItem miCopy = new ToolStripMenuItem("Копировать сообщение");
          ToolStripMenuItem miView = new ToolStripMenuItem("Просмотреть изображение");
          ToolStripMenuItem miDel = new ToolStripMenuItem("Удалить сообщение");
          ToolStripMenuItem miDelTab = new ToolStripMenuItem("Удалить вкладку");
          miCopy.Click += delegate { CopyMessage(pc); };
          miView.Click += delegate { ShowImagePreview(pc.MenuMsgId); };
          miDel.Click += delegate { DeleteMessage(pc); };
          miDelTab.Click += delegate {
            currentId = pc.Page.Tag as string;
            DoDelete();
          };
          menu.Items.Add(miCopy);
          menu.Items.Add(miView);
          menu.Items.Add(miDel);
          menu.Items.Add(new ToolStripSeparator());
          menu.Items.Add(miDelTab);
          menu.Opening += delegate {
            bool has = pc.MenuMsgId.Length > 0;
            bool isImg = pc.MenuKind == "image";
            miCopy.Enabled = has;
            miCopy.Text = isImg ? "Копировать изображение в буфер" : "Копировать сообщение";
            miView.Visible = isImg;
            miView.Enabled = has;
            miDel.Enabled = has;
          };
          view.ContextMenuStrip = menu;
          view.MouseDown += delegate(object s, MouseEventArgs e) {
            if (e.Button != MouseButtons.Right) return;
            int idx = view.GetCharIndexFromPosition(e.Location);
            pc.MenuMsgId = "";
            pc.MenuText = "";
            pc.MenuKind = "";
            foreach (MsgRange r in pc.Ranges) {
              if (idx >= r.Start && idx <= r.End) {
                pc.MenuMsgId = r.Id;
                pc.MenuText = r.Text;
                pc.MenuKind = r.Kind;
                break;
              }
            }
          };

          bottom.Controls.Add(input);
          bottom.Controls.Add(actions);
          page.Controls.Add(view);
          page.Controls.Add(bottom);
          tabs.TabPages.Add(page);
          pages[t.Id] = pc;
        }
        int select = 0;
        bool found = false;
        if (currentId.Length > 0) {
          for (int i = 0; i < snap.Count; i++) {
            if (snap[i].Id == currentId) { select = i; found = true; break; }
          }
        }
        if (tabs.TabPages.Count > 0) {
          tabs.SelectedIndex = select;
          if (!found) currentId = snap.Count > 0 ? snap[select].Id : "";
        } else {
          currentId = "";
        }
      } finally {
        tabs.ResumeLayout();
      }
    }

    private void UpdatePage(PageControls pc, ChatTab t)
    {
      StringBuilder sb = new StringBuilder();
      foreach (ChatMsg m in t.Messages) {
        sb.Append('[').Append(TimeLabel(m.Ts)).Append("] ").Append(m.Out ? "Вы" : (m.From.Length > 0 ? m.From : "?"));
        string st = StatusLabel(m.Status);
        if (st.Length > 0) sb.Append(" · ").Append(st);
        sb.Append('\n').Append(m.Text).Append("\n\n");
      }
      string text = sb.ToString();
      if (text == pc.LastText) return;
      pc.LastText = text;
      bool atEnd = pc.View.TextLength == 0 || pc.View.SelectionStart >= pc.View.TextLength - 1;
      pc.View.SuspendLayout();
      pc.View.Clear();
      pc.Ranges.Clear();
      if (t.Messages.Count == 0) {
        pc.View.SelectionColor = Muted;
        pc.View.AppendText(t.Peer.Length > 0
          ? "Чат с " + t.Peer + ". Напишите сообщение — оно уйдёт в менеджер на том ПК.\r\n"
          : "Локальный чат. Чтобы общаться между компьютерами, укажите ПК (IP или IP:порт) и сохраните.\r\n");
      } else {
        foreach (ChatMsg m in t.Messages) {
          int rangeStart = pc.View.TextLength;
          Color headColor = m.Out ? Accent : Blue;
          pc.View.SelectionStart = pc.View.TextLength;
          pc.View.SelectionColor = Muted;
          pc.View.AppendText("[" + TimeLabel(m.Ts) + "] ");
          pc.View.SelectionStart = pc.View.TextLength;
          pc.View.SelectionColor = headColor;
          pc.View.AppendText(m.Out ? "Вы" : (m.From.Length > 0 ? m.From : "?"));
          string st = StatusLabel(m.Status);
          if (st.Length > 0) {
            pc.View.SelectionStart = pc.View.TextLength;
            pc.View.SelectionColor = m.Status.StartsWith("failed") ? Err : (m.Status == "sending" ? Warn : Muted);
            pc.View.AppendText(" · " + st);
          }
          pc.View.SelectionStart = pc.View.TextLength;
          pc.View.SelectionColor = Fg;
          string body = m.Kind == "image"
            ? ImageLabel(m) + (m.Text.Length > 0 ? "\n" + m.Text : "")
            : m.Text;
          pc.View.AppendText("\r\n" + body.Replace("\r\n", "\n").Replace("\n", "\r\n") + "\r\n\r\n");
          MsgRange range = new MsgRange();
          range.Start = rangeStart;
          range.End = pc.View.TextLength;
          range.Id = m.Id;
          range.Text = body;
          range.Kind = m.Kind;
          pc.Ranges.Add(range);
        }
      }
      pc.View.ResumeLayout();
      if (atEnd) ScrollToEnd(pc.View);
    }

    private static void ScrollToEnd(RichTextBox view)
    {
      try {
        view.SelectionStart = view.TextLength;
        view.SelectionLength = 0;
        view.ScrollToCaret();
      } catch { }
    }

    private static string TimeLabel(long ts)
    {
      if (ts <= 0) return "--:--";
      try {
        return new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(ts).ToLocalTime()
          .ToString("HH:mm", CultureInfo.InvariantCulture);
      } catch { return "--:--"; }
    }

    private static string ImageLabel(ChatMsg m)
    {
      string s = "[изображение";
      if (m.Name.Length > 0) s += " " + m.Name;
      if (m.Size > 0) s += " · " + FormatSize(m.Size);
      return s + "]";
    }

    private static string FormatSize(long n)
    {
      if (n < 1024) return n.ToString(CultureInfo.InvariantCulture) + " Б";
      if (n < 1024 * 1024) return Math.Max(1, (int)Math.Round(n / 1024.0)).ToString(CultureInfo.InvariantCulture) + " КБ";
      return (n / (1024.0 * 1024.0)).ToString("0.0", CultureInfo.InvariantCulture) + " МБ";
    }

    private static string StatusLabel(string status)
    {
      if (string.IsNullOrEmpty(status)) return "";
      if (status == "sending") return "отправка…";
      if (status == "sent") return "доставлено";
      if (status.StartsWith("failed")) return "ошибка " + status.Substring(6).Trim(' ', ':');
      return status;
    }
  }
}

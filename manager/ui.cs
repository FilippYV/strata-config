// WinForms UI: dark panels, custom paint, model/group buttons, hotkeys.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Diagnostics;
using System.IO;
using System.Windows.Forms;

namespace StrataManager
{
  internal sealed class MainForm : Form
  {
    private static readonly Color Bg = Color.FromArgb(18, 18, 26);
    private static readonly Color Card = Color.FromArgb(27, 27, 36);
    private static readonly Color Border = Color.FromArgb(42, 42, 54);
    private static readonly Color Fg = Color.FromArgb(232, 234, 242);
    private static readonly Color Muted = Color.FromArgb(138, 143, 163);
    private static readonly Color Accent = Color.FromArgb(46, 204, 113);
    private static readonly Color Warn = Color.FromArgb(226, 166, 69);
    private static readonly Color Err = Color.FromArgb(228, 101, 90);

    private readonly Manager mgr;
    private readonly Panel pnlStatus;
    private readonly Panel pnlSpeed;
    private readonly Panel pnlHw;
    private readonly Panel pnlModels;
    private readonly Panel pnlCtl;
    private readonly Panel pnlLog;
    private readonly FlowLayoutPanel flModels = new FlowLayoutPanel();
    private readonly FlowLayoutPanel flCtl = new FlowLayoutPanel();
    private readonly List<Button> modelButtons = new List<Button>();
    private readonly Button btnStart = new Button();
    private readonly Button btnStop = new Button();
    private readonly Button btnCancel = new Button();
    private readonly Button btnRestart = new Button();
    private readonly Button btnDash = new Button();
    private readonly Button btnSettings = new Button();
    private readonly Button btnLaunch = new Button();
    private readonly CheckBox chkIdle = new CheckBox();
    private readonly NumericUpDown numIdle = new NumericUpDown();
    private readonly Timer ticker = new Timer();
    private readonly NotifyIcon tray = new NotifyIcon();
    private readonly ContextMenuStrip trayMenu = new ContextMenuStrip();
    private bool startHidden;
    private bool exiting;
    private bool trayTipShown;

    public MainForm(Manager m, bool startMinimized = false)
    {
      mgr = m;
      startHidden = startMinimized;
        Text = "Strata Model Manager";
      BackColor = Bg;
      ForeColor = Fg;
      KeyPreview = true;
      MinimumSize = new Size(600, 420);
      Size = new Size(700, 470);

      TableLayoutPanel grid = new TableLayoutPanel();
      grid.Dock = DockStyle.Fill;
      grid.ColumnCount = 1;
      grid.RowCount = 6;
      grid.Padding = new Padding(8);
      grid.BackColor = Bg;
      grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
      grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 108));
      grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 66));
      grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
      grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
      grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 58));

      // two tabs: the dashboard panels and the launch-card editor
      TabControl tabs = new TabControl();
      tabs.Dock = DockStyle.Fill;
      tabs.BackColor = Bg;
      tabs.ForeColor = Fg;
      TabPage tabModels = new TabPage("Models");
      tabModels.BackColor = Bg;
      tabModels.Controls.Add(grid);
      TabPage tabLaunch = new TabPage("Launch");
      tabLaunch.BackColor = Bg;
      tabLaunch.Controls.Add(new LaunchEditorPanel(mgr));
      TabPage tabChat = new TabPage("Chat");
      tabChat.BackColor = Bg;
      tabChat.Controls.Add(new ChatPanel(mgr));
      tabs.TabPages.Add(tabModels);
      tabs.TabPages.Add(tabLaunch);
      tabs.TabPages.Add(tabChat);
      Controls.Add(tabs);

      pnlStatus = MakePanel("pnlStatus");
      pnlSpeed = MakePanel("pnlSpeed");
      pnlHw = MakePanel("pnlHw");
      pnlModels = MakePanel("pnlModels");
      pnlCtl = MakePanel("pnlCtl");
      pnlLog = MakePanel("pnlLog");

      pnlModels.Controls.Add(flModels);
      flModels.Dock = DockStyle.Fill;
      flModels.WrapContents = true;
      flModels.BackColor = Card;
      // all groups render at once: without scrolling the lower ones fall off the panel
      flModels.AutoScroll = true;

      pnlCtl.Controls.Add(flCtl);
      flCtl.Dock = DockStyle.Fill;
      flCtl.WrapContents = false;
      flCtl.BackColor = Card;

      grid.Controls.Add(pnlStatus, 0, 0);
      grid.Controls.Add(pnlSpeed, 0, 1);
      grid.Controls.Add(pnlHw, 0, 2);
      grid.Controls.Add(pnlModels, 0, 3);
      grid.Controls.Add(pnlCtl, 0, 4);
      grid.Controls.Add(pnlLog, 0, 5);

      pnlStatus.Paint += delegate(object s, PaintEventArgs e) { PaintStatus(e); };
      pnlSpeed.Paint += delegate(object s, PaintEventArgs e) { PaintSpeed(e); };
      pnlHw.Paint += delegate(object s, PaintEventArgs e) { PaintHw(e); };
      pnlLog.Paint += delegate(object s, PaintEventArgs e) { PaintLog(e); };

      BuildControls();
      BuildGroups();

      // tray icon: minimize / close hide the window here; the model keeps serving
      Icon appIcon = null;
      try {
        string ico = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "strata.ico");
        if (File.Exists(ico)) appIcon = new Icon(ico);
      } catch { }
      tray.Icon = appIcon != null ? appIcon : SystemIcons.Application;
      tray.Text = "Strata Manager";
      trayMenu.Items.Add("Открыть", null, delegate(object s, EventArgs e) { RestoreFromTray(); });
      trayMenu.Items.Add("Dashboard", null, delegate(object s, EventArgs e) {
        try { Process.Start(mgr.Cfg.DashboardUrl); } catch (Exception ex) { mgr.LogLine("dashboard: " + ex.Message); }
      });
      trayMenu.Items.Add("Чат", null, delegate(object s, EventArgs e) {
        RestoreFromTray();
        tabs.SelectedTab = tabChat;
      });
      trayMenu.Items.Add(new ToolStripSeparator());
      trayMenu.Items.Add("Выход", null, delegate(object s, EventArgs e) { exiting = true; Close(); });
      tray.ContextMenuStrip = trayMenu;
      tray.DoubleClick += delegate(object s, EventArgs e) { RestoreFromTray(); };
      tray.Visible = true;
      Resize += delegate(object s, EventArgs e) {
        if (WindowState == FormWindowState.Minimized) HideToTray();
      };
      FormClosing += delegate(object s, FormClosingEventArgs e) {
        if (!exiting && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; HideToTray(); }
      };
      FormClosed += delegate(object s, FormClosedEventArgs e) { tray.Visible = false; tray.Dispose(); };

      ticker.Interval = 900;
      ticker.Tick += delegate(object s, EventArgs e) {
        mgr.RequestModelRefresh();
        pnlStatus.Invalidate();
        pnlSpeed.Invalidate();
        pnlHw.Invalidate();
        pnlLog.Invalidate();
        HighlightModels();
        UpdateTrayText();
      };
      ticker.Start();

      KeyDown += delegate(object s, KeyEventArgs e) {
        // the chat tab takes plain letters (S/R/C) and Enter as text, not as hotkeys
        if (tabs.SelectedTab == tabChat) return;
        if (e.KeyCode == Keys.Enter) { mgr.RequestModel(mgr.SelectedId); e.Handled = true; }
        else if (e.KeyCode == Keys.S) { mgr.StopEngine(); e.Handled = true; }
        else if (e.KeyCode == Keys.R) { mgr.RestartEngine(); e.Handled = true; }
        // C: drop a queued/loading swap without killing the engine (the CLI call
        // itself cannot be interrupted, but its result is discarded)
        else if (e.KeyCode == Keys.C) { mgr.CancelRequest(); e.Handled = true; }
        else if (e.KeyCode == Keys.Escape) HideToTray();
      };
    }

    // --tray: create the handle but keep the window hidden from the first show
    protected override void SetVisibleCore(bool value)
    {
      if (startHidden && !IsHandleCreated) {
        CreateHandle();
        startHidden = false;
        value = false;
      }
      base.SetVisibleCore(value);
    }

    private void HideToTray()
    {
      if (!Visible && !ShowInTaskbar) return;
      Hide();
      WindowState = FormWindowState.Normal;
      if (!trayTipShown) {
        trayTipShown = true;
        try { tray.ShowBalloonTip(1500, "Strata Manager", "Свёрнут в трей. Двойной клик — открыть.", ToolTipIcon.Info); } catch { }
      }
    }

    private void RestoreFromTray()
    {
      Show();
      WindowState = FormWindowState.Normal;
      Activate();
      BringToFront();
    }

    private void UpdateTrayText()
    {
      string phase = mgr.Phase;
      string preset = mgr.LoadedPreset;
      string t = (phase == "loading" || phase == "unloading") ? phase + " " + mgr.PhasePreset
        : preset != null ? "loaded: " + preset : "stopped";
      t = "Strata Manager — " + t;
      if (t.Length > 63) t = t.Substring(0, 63);
      if (tray.Text != t) tray.Text = t;
    }

    private static Panel MakePanel(string name)
    {
      Panel p = new Panel();
      p.Name = name;
      p.Dock = DockStyle.Fill;
      p.BackColor = Card;
      p.Margin = new Padding(4);
      return p;
    }

    private static Button MakeButton(string text, int width)
    {
      Button b = new Button();
      b.Text = text;
      b.Width = width;
      b.Height = 26;
      b.Margin = new Padding(3, 3, 3, 3);
      b.FlatStyle = FlatStyle.Flat;
      b.BackColor = Color.FromArgb(34, 34, 46);
      b.ForeColor = Fg;
      b.FlatAppearance.BorderColor = Border;
      b.FlatAppearance.MouseOverBackColor = Color.FromArgb(46, 46, 62);
      return b;
    }

    private void BuildControls()
    {
      btnStart.Text = "Start";
      btnStart.Click += delegate(object s, EventArgs e) { mgr.RequestModel(mgr.SelectedId); };
      btnStop.Text = "Stop";
      btnStop.Click += delegate(object s, EventArgs e) { mgr.StopEngine(); };
      btnCancel.Text = "Cancel swap";
      btnCancel.Click += delegate(object s, EventArgs e) { mgr.CancelRequest(); };
      btnRestart.Text = "Restart";
      btnRestart.Click += delegate(object s, EventArgs e) { mgr.RestartEngine(); };
      btnDash.Text = "Dashboard 8090";
      btnDash.Click += delegate(object s, EventArgs e) {
        try { Process.Start(mgr.Cfg.DashboardUrl); } catch (Exception ex) { mgr.LogLine("dashboard: " + ex.Message); }
      };

      chkIdle.Text = "idle eviction";
      chkIdle.ForeColor = Muted;
      chkIdle.AutoSize = true;
      chkIdle.Checked = mgr.IdleOn;
      chkIdle.CheckedChanged += delegate(object s, EventArgs e) { mgr.SetIdle(chkIdle.Checked, (int)numIdle.Value); };
      numIdle.Minimum = 1;
      numIdle.Maximum = 180;
      numIdle.Value = Math.Max(1, Math.Min(180, mgr.IdleMin));
      numIdle.Width = 52;
      numIdle.ForeColor = Fg;
      numIdle.BackColor = Color.FromArgb(34, 34, 46);
      numIdle.ValueChanged += delegate(object s, EventArgs e) { if (chkIdle.Checked) mgr.SetIdle(true, (int)numIdle.Value); };

      flCtl.Controls.Add(btnStart);
      flCtl.Controls.Add(btnStop);
      flCtl.Controls.Add(btnCancel);
      flCtl.Controls.Add(btnRestart);
      flCtl.Controls.Add(btnDash);
      flCtl.Controls.Add(chkIdle);
      flCtl.Controls.Add(numIdle);

      btnSettings.Text = "Settings";
      btnSettings.Click += delegate(object s, EventArgs e) { OpenSettings(); };
      flCtl.Controls.Add(btnSettings);

      btnLaunch.Text = "Launch params";
      btnLaunch.Click += delegate(object s, EventArgs e) {
        using (LaunchEditorForm lf = new LaunchEditorForm(mgr)) lf.ShowDialog(this);
        BuildGroups();
      };
      flCtl.Controls.Add(btnLaunch);
    }

    private void OpenSettings()
    {
      using (SettingsForm sf = new SettingsForm(mgr)) sf.ShowDialog(this);
      // config may have been hot-reloaded: resync runtime toggle and rebuild lists
      chkIdle.Checked = mgr.IdleOn;
      numIdle.Value = Math.Max(numIdle.Minimum, Math.Min(numIdle.Maximum, mgr.IdleMin));
      BuildGroups();
    }

    // every group and its models render at once: the panel is a scrolling list, not a tab
    private void BuildGroups()
    {
      flModels.Controls.Clear();
      modelButtons.Clear();
      foreach (Group g in mgr.Groups) {
        Label hdr = new Label();
        hdr.AutoSize = true;
        hdr.Text = g.Name;
        hdr.ForeColor = Accent;
        hdr.Margin = new Padding(3, 8, 8, 2);
        flModels.Controls.Add(hdr);
        foreach (Spec spec in g.Items) {
          Button mb = MakeButton(spec.Name + (spec.Image ? "  [img]" : "") + "  " + (spec.Context / 1024) + "k", 210);
          mb.Tag = spec.Id;
          if (spec.PresetMissing) { mb.Enabled = false; mb.ForeColor = Err; mb.Text = spec.Name + "  (no preset)"; }
          Spec captured = spec;
          mb.Click += delegate(object o, EventArgs e) { mgr.RequestModel(captured.Id); HighlightModels(); };
          modelButtons.Add(mb);
          flModels.Controls.Add(mb);
        }
      }
      HighlightModels();
    }

    private void HighlightModels()
    {
      string phase = mgr.Phase;
      string phasePreset = mgr.PhasePreset;
      foreach (Button b in modelButtons) {
        if (!b.Enabled) continue;
        Spec s = mgr.Find(b.Tag as string);
        bool loaded = s != null && mgr.LoadedPreset == s.Preset;
        bool loading = s != null && phase == "loading" && phasePreset == s.Preset;
        bool unloading = s != null && phase == "unloading" && phasePreset == s.Preset;
        b.BackColor = (loading || unloading) ? Color.FromArgb(58, 47, 24)
          : loaded ? Color.FromArgb(30, 56, 42) : Color.FromArgb(34, 34, 46);
        b.ForeColor = (loading || unloading) ? Warn : loaded ? Accent : Muted;
      }
    }

    private void PaintStatus(PaintEventArgs e)
    {
      Graphics g = e.Graphics;
      string preset = mgr.LoadedPreset;
      // a transition shows even when nothing is ready yet, otherwise a long load or
      // unload looks like an idle engine
      string phase = mgr.Phase;
      string phasePreset = mgr.PhasePreset;
      string line;
      if (phase == "loading" || phase == "unloading")
        line = (phase == "loading" ? "loading " : "unloading ") + phasePreset +
          "   " + mgr.PhaseSeconds + "s" +
          (mgr.StopPending && phase == "loading" ? "   then unload" : "") +
          "   engine :" + mgr.Cfg.EnginePort;
      else if (mgr.StopPending)
        line = "unloading   stop queued   engine :" + mgr.Cfg.EnginePort;
      else if (preset != null)
        line = preset + "   " + mgr.LoadedCanonical + "   ctx " + mgr.LoadedContext +
          (mgr.LoadedImage ? "   image" : "") + "   engine :" + mgr.Cfg.EnginePort +
          "   pid " + mgr.HostPid + "/" + mgr.ServerPid;
      else if (mgr.ActivePreset.Length > 0)
        line = "loading " + mgr.ActivePreset + "   engine :" + mgr.Cfg.EnginePort;
      else
        line = "engine stopped   selected " + mgr.SelectedId;
      Color c = preset != null && phase != "unloading" ? (mgr.ErrorLine.Length > 0 ? Err : Accent)
        : phase.Length > 0 || mgr.StopPending ? Warn : Muted;
      Draw(g, line, 9f, c, 0, 0);
      if (mgr.ErrorLine.Length > 0) Draw(g, mgr.ErrorLine, 8f, Err, 0, 16);
      string mode = mgr.RouterBound ? ":" + mgr.Cfg.PublicPort + " proxy" : ":" + mgr.Cfg.PublicPort + " observer";
      DrawRight(g, mode, 8f, Muted, pnlStatus.Width - 1, 0);
    }

    private void PaintSpeed(PaintEventArgs e)
    {
      Graphics g = e.Graphics;
      int w = pnlSpeed.Width;
      DrawCard(g, new Rectangle(0, 0, w / 3, pnlSpeed.Height), Fmt(mgr.DecodeNow()), "t/s  decode", Accent);
      DrawCard(g, new Rectangle(w / 3 + 4, 0, w / 3, pnlSpeed.Height), Fmt(mgr.PrefillLast()), "t/s  prefill", Warn);
      DrawCard(g, new Rectangle(2 * w / 3 + 8, 0, w / 3 - 8, pnlSpeed.Height), Fmt(mgr.ManagerMib) + " MB", "manager ram", Fg);
      double[] hist = mgr.DecodeHistory();
      if (hist.Length > 1) {
        Rectangle r = new Rectangle(4, pnlSpeed.Height - 26, w - 8, 22);
        double max = 1;
        foreach (double v in hist) if (v > max) max = v;
        using (Pen pen = new Pen(Color.FromArgb(120, 46, 204, 113), 1.5f)) {
          PointF[] pts = new PointF[Math.Min(hist.Length, r.Width)];
          int n = pts.Length;
          for (int i = 0; i < n; i++) {
            double v = hist[hist.Length - n + i];
            pts[i] = new PointF(r.Left + i, r.Bottom - (float)(v / max) * r.Height);
          }
          g.DrawLines(pen, pts);
        }
      }
    }

    private void DrawCard(Graphics g, Rectangle r, string big, string label, Color color)
    {
      // brushes and pens are GDI handles: allocating them per paint leaks a few per second
      using (SolidBrush fill = new SolidBrush(Color.FromArgb(34, 34, 46)))
      using (Pen border = new Pen(Border)) {
        g.FillRectangle(fill, r);
        g.DrawRectangle(border, r);
      }
      Draw(g, big, 18f, color, r.Left + 8, r.Top + 6);
      Draw(g, label, 8f, Muted, r.Left + 8, r.Top + 34);
    }

    private void PaintHw(PaintEventArgs e)
    {
      Graphics g = e.Graphics;
      int y = 2;
      List<Dictionary<string, object>> gpus = mgr.Gpus();
      foreach (Dictionary<string, object> gpu in gpus) {
        string name = Json.Str(gpu, "name", "gpu");
        double used = Json.Num(gpu, "mem_used", 0) / 1073741824.0;
        double total = Json.Num(gpu, "mem_total", 0) / 1073741824.0;
        double util = Json.Num(gpu, "util", 0);
        double temp = Json.Num(gpu, "temp", 0);
        Draw(g, name + "   util " + Fmt(util) + "%   vram " + Fmt(used) + "/" + Fmt(total) + " GiB   " + Fmt(temp) + "C",
          8.5f, util > 0 ? Accent : Muted, 0, y);
        y += 15;
      }
      Draw(g, "RAM " + Fmt(mgr.RamUsed() / 1073741824.0) + "/" + Fmt(mgr.RamTotal() / 1073741824.0) + " GiB   cpu " +
        Fmt(mgr.CpuPct()) + "%   " + mgr.NvidiaLines.Count + " nvidia rows", 8.5f, Muted, 0, y);
    }

    private void PaintLog(PaintEventArgs e)
    {
      Graphics g = e.Graphics;
      List<string> lines = mgr.LogTail(4);
      int y = 2;
      foreach (string l in lines) { Draw(g, l, 8f, Muted, 0, y); y += 13; }
    }

    private static void Draw(Graphics g, string text, float size, Color color, int x, int y)
    {
      using (Font f = new Font("Segoe UI", size, size >= 16 ? FontStyle.Bold : FontStyle.Regular))
      using (SolidBrush brush = new SolidBrush(color))
        g.DrawString(text, f, brush, x, y);
    }

    private static void DrawRight(Graphics g, string text, float size, Color color, int right, int y)
    {
      using (Font f = new Font("Segoe UI", size)) {
        SizeF sz = g.MeasureString(text, f);
        Draw(g, text, size, color, Math.Max(0, right - (int)sz.Width), y);
      }
    }

    private static string Fmt(double v)
    {
      // invariant: the panels mix numbers with JSON state output, a comma decimal (many
      // locales) would read as a list separator there
      return v.ToString("F1", CultureInfo.InvariantCulture);
    }
  }
}

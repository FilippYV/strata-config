// Settings window: edit router.json/groups.json (models, groups, behavior),
// hot-reload into the running manager, save/load named config profiles.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;

namespace StrataManager
{
  internal sealed class SettingsForm : Form
  {
    private static readonly Color Bg = Color.FromArgb(18, 18, 26);
    private static readonly Color Card = Color.FromArgb(27, 27, 36);
    private static readonly Color Border = Color.FromArgb(42, 42, 54);
    private static readonly Color Fg = Color.FromArgb(232, 234, 242);
    private static readonly Color Muted = Color.FromArgb(138, 143, 163);
    private static readonly Color Accent = Color.FromArgb(46, 204, 113);
    private static readonly Color Err = Color.FromArgb(228, 101, 90);

    private class GData
    {
      public string Name = "";
      public string Default = "";
      public List<string> Ids = new List<string>();
    }

    private readonly Manager mgr;
    private readonly TabControl tabs = new TabControl();
    private readonly ListView lvModels = new ListView();
    private readonly ListView lvGroups = new ListView();
    private readonly ComboBox cmbProfiles = new ComboBox();
    private readonly Label status = new Label();
    private readonly TextBox tbStrata = MakeBox();
    private readonly TextBox tbKey = MakeBox();
    private readonly TextBox tbWork = MakeBox();
    private readonly TextBox tbDash = MakeBox();
    private readonly TextBox tbLog = MakeBox();
    private readonly TextBox tbClockTask = MakeBox();
    private readonly TextBox tbClockArgs = MakeBox();
    private readonly TextBox tbClockScript = MakeBox();
    private readonly NumericUpDown numPublic = MakeNum(0, 65535);
    private readonly NumericUpDown numEngine = MakeNum(0, 65535);
    private readonly NumericUpDown numSwap = MakeNum(5, 600);
    private readonly NumericUpDown numStatus = MakeNum(100, 10000);
    private readonly NumericUpDown numMetrics = MakeNum(100, 10000);
    private readonly NumericUpDown numGpu = MakeNum(100, 60000);
    private readonly NumericUpDown numIdleG = MakeNum(1, 180);
    private readonly CheckBox chkIdleG = MakeCheck("idle eviction");
    private readonly CheckBox chkWarmG = MakeCheck("warm-up on first request");
    private readonly NumericUpDown numWarmG = MakeNum(1, 512);
    private readonly NumericUpDown numWarmPrefillG = MakeNum(0, 16384);

    public SettingsForm(Manager m)
    {
      mgr = m;
      Text = "Strata Manager — settings";
      BackColor = Bg;
      ForeColor = Fg;
      Size = new Size(900, 580);
      MinimumSize = new Size(760, 480);
      StartPosition = FormStartPosition.CenterParent;

      Button btnApply = MakeBtn("Save + apply", 120, Accent);
      Button btnRevert = MakeBtn("Reload files", 100, Fg);
      Button btnClose = MakeBtn("Close", 70, Fg);

      FlowLayoutPanel bottom = new FlowLayoutPanel();
      bottom.Dock = DockStyle.Bottom;
      bottom.Height = 42;
      bottom.Padding = new Padding(8, 5, 8, 0);
      bottom.BackColor = Bg;
      bottom.WrapContents = false;
      bottom.Controls.Add(btnApply);
      bottom.Controls.Add(btnRevert);
      bottom.Controls.Add(btnClose);
      status.AutoSize = true;
      status.ForeColor = Muted;
      status.Padding = new Padding(6, 8, 0, 0);
      bottom.Controls.Add(status);

      btnApply.Click += delegate(object s, EventArgs e) { Apply(); };
      btnRevert.Click += delegate(object s, EventArgs e) { ReloadFromDisk(); };
      btnClose.Click += delegate(object s, EventArgs e) { Close(); };

      tabs.Dock = DockStyle.Fill;

      TabPage tpGeneral = new TabPage("General");
      tpGeneral.BackColor = Card; tpGeneral.ForeColor = Fg;
      tpGeneral.Controls.Add(BuildGeneralPanel());
      TabPage tpModels = new TabPage("Models");
      tpModels.BackColor = Card; tpModels.ForeColor = Fg;
      tpModels.Controls.Add(BuildModelsPanel());
      TabPage tpGroups = new TabPage("Groups");
      tpGroups.BackColor = Card; tpGroups.ForeColor = Fg;
      tpGroups.Controls.Add(BuildGroupsPanel());
      TabPage tpProfiles = new TabPage("Profiles");
      tpProfiles.BackColor = Card; tpProfiles.ForeColor = Fg;
      tpProfiles.Controls.Add(BuildProfilesPanel());
      tabs.TabPages.Add(tpGeneral);
      tabs.TabPages.Add(tpModels);
      tabs.TabPages.Add(tpGroups);
      tabs.TabPages.Add(tpProfiles);

      Controls.Add(tabs);
      Controls.Add(bottom);
      KeyPreview = true;
      KeyDown += delegate(object s, KeyEventArgs e) { if (e.KeyCode == Keys.Escape) Close(); };

      LoadFromCfg();
      RefreshProfiles();
    }

    private void Status(string text, bool bad)
    {
      status.Text = text;
      status.ForeColor = bad ? Err : (text.Length > 0 ? Accent : Muted);
    }

    // ---------- small control helpers ----------------------------------------

    private static TextBox MakeBox() { return new TextBox(); }

    private static NumericUpDown MakeNum(int min, int max)
    {
      NumericUpDown n = new NumericUpDown();
      n.Minimum = min;
      n.Maximum = max;
      n.Width = 110;
      n.BorderStyle = BorderStyle.FixedSingle;
      return n;
    }

    private static CheckBox MakeCheck(string text)
    {
      CheckBox c = new CheckBox();
      c.Text = text;
      c.AutoSize = true;
      c.ForeColor = Muted;
      return c;
    }

    private static Label MakeHint(string text)
    {
      Label l = new Label();
      l.Text = text;
      l.ForeColor = Muted;
      l.AutoSize = true;
      l.Padding = new Padding(6, 5, 0, 0);
      return l;
    }

    private static Button MakeBtn(string text, int width, Color fore)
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
      return b;
    }

    private static int ClampNum(NumericUpDown n, int v)
    {
      if (v < n.Minimum) return (int)n.Minimum;
      if (v > n.Maximum) return (int)n.Maximum;
      return v;
    }

    // ---------- General tab ---------------------------------------------------

    private Control BuildGeneralPanel()
    {
      TableLayoutPanel g = new TableLayoutPanel();
      g.Dock = DockStyle.Fill;
      g.ColumnCount = 2;
      g.Padding = new Padding(10);
      g.AutoScroll = true;
      g.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 190));
      g.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
      g.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
      g.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
      g.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
      g.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
      g.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
      g.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
      g.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
      g.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
      g.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
      g.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
      g.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
      g.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
      g.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
      g.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));

      AddRow(g, 0, "public port (restart)", numPublic);
      AddRow(g, 1, "engine port", numEngine);
      AddRow(g, 2, "swap timeout, s", numSwap);
      AddRow(g, 3, "status poll, ms", numStatus);
      AddRow(g, 4, "metrics poll, ms", numMetrics);
      AddRow(g, 5, "gpu poll, ms", numGpu);
      FlowLayoutPanel idleRow = new FlowLayoutPanel();
      idleRow.AutoSize = true;
      idleRow.Controls.Add(chkIdleG);
      chkIdleG.CheckedChanged += delegate(object s, EventArgs e) { numIdleG.Enabled = chkIdleG.Checked; };
      numIdleG.Enabled = chkIdleG.Checked;
      idleRow.Controls.Add(numIdleG);
      AddRow(g, 6, "idle eviction", idleRow);
      AddRow(g, 7, "strata.cmd", tbStrata);
      AddRow(g, 8, "api key file", tbKey);
      AddRow(g, 9, "work dir", tbWork);
      AddRow(g, 10, "dashboard url", tbDash);
      AddRow(g, 11, "log file", tbLog);
      tbClockTask.Width = 110; tbClockArgs.Width = 320;
      FlowLayoutPanel clockRow = new FlowLayoutPanel();
      clockRow.AutoSize = true;
      clockRow.Controls.Add(tbClockTask);
      clockRow.Controls.Add(tbClockArgs);
      AddRow(g, 12, "clock task / args", clockRow);
      AddRow(g, 13, "clock script (elevated)", tbClockScript);
      FlowLayoutPanel warmRow = new FlowLayoutPanel();
      warmRow.AutoSize = true;
      warmRow.Controls.Add(chkWarmG);
      chkWarmG.CheckedChanged += delegate(object s, EventArgs e) {
        numWarmG.Enabled = chkWarmG.Checked;
        numWarmPrefillG.Enabled = chkWarmG.Checked;
      };
      warmRow.Controls.Add(MakeHint("decode"));
      warmRow.Controls.Add(numWarmG);
      warmRow.Controls.Add(MakeHint("prefill"));
      warmRow.Controls.Add(numWarmPrefillG);
      AddRow(g, 14, "warm-up (first request)", warmRow);
      return g;
    }

    private void AddRow(TableLayoutPanel g, int row, string label, Control c)
    {
      Label l = new Label();
      l.Text = label;
      l.ForeColor = Muted;
      l.AutoSize = false;
      l.Dock = DockStyle.Fill;
      l.TextAlign = ContentAlignment.MiddleLeft;
      if (c is TextBox) ((TextBox)c).Width = 500;
      for (int i = g.RowStyles.Count; i <= row; i++) g.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
      g.Controls.Add(l, 0, row);
      g.Controls.Add(c, 1, row);
    }

    // ---------- Models tab ----------------------------------------------------

    private Control BuildModelsPanel()
    {
      lvModels.View = View.Details;
      lvModels.FullRowSelect = true;
      lvModels.MultiSelect = false;
      lvModels.HideSelection = true;
      lvModels.Dock = DockStyle.Fill;
      lvModels.BackColor = Card;
      lvModels.ForeColor = Fg;
      lvModels.Columns.Add("id", 170);
      lvModels.Columns.Add("preset", 190);
      lvModels.Columns.Add("canonical", 235);
      lvModels.Columns.Add("name", 240);
      lvModels.Columns.Add("ctx", 65);
      lvModels.Columns.Add("img", 40);
      lvModels.Columns.Add("clock", 50);

      FlowLayoutPanel side = new FlowLayoutPanel();
      side.FlowDirection = FlowDirection.TopDown;
      side.Dock = DockStyle.Right;
      side.Width = 120;
      side.Padding = new Padding(6, 6, 0, 0);
      side.WrapContents = false;
      Button bAdd = MakeBtn("Add", 100, Accent);
      Button bEdit = MakeBtn("Edit", 100, Fg);
      Button bClone = MakeBtn("Duplicate", 100, Fg);
      Button bDel = MakeBtn("Delete", 100, Err);
      bDel.Click += delegate(object s, EventArgs e) { DeleteModel(); };
      bClone.Click += delegate(object s, EventArgs e) {
        if (lvModels.SelectedItems.Count == 0) return;
        ModelDialog((Spec)lvModels.SelectedItems[0].Tag, true);
      };
      bEdit.Click += delegate(object s, EventArgs e) {
        if (lvModels.SelectedItems.Count > 0) ModelDialog((Spec)lvModels.SelectedItems[0].Tag, false);
      };
      bAdd.Click += delegate(object s, EventArgs e) { ModelDialog(null, false); };
      side.Controls.Add(bAdd);
      side.Controls.Add(bEdit);
      side.Controls.Add(bClone);
      side.Controls.Add(bDel);

      Panel p = new Panel();
      p.Dock = DockStyle.Fill;
      p.Controls.Add(lvModels);
      p.Controls.Add(side);
      return p;
    }

    private void FillModelRow(ListViewItem it, Spec s)
    {
      it.Text = s.Id;
      it.SubItems[0].Text = s.Id;
      it.SubItems[1].Text = s.Preset;
      it.SubItems[2].Text = s.Canonical;
      it.SubItems[3].Text = s.Name;
      it.SubItems[4].Text = (s.Context / 1024) + "k";
      it.SubItems[5].Text = s.Image ? "yes" : "";
      it.SubItems[6].Text = s.Clock ? "locks" : "";
    }

    private void AddModelRow(Spec s)
    {
      ListViewItem it = new ListViewItem();
      for (int i = 0; i < 7; i++) it.SubItems.Add("");
      FillModelRow(it, s);
      it.Tag = s;
      lvModels.Items.Add(it);
    }

    private Spec FindSpecRow(string id)
    {
      foreach (ListViewItem it in lvModels.Items) {
        Spec s = it.Tag as Spec;
        if (s != null && s.Id == id) return s;
      }
      return null;
    }

    private ListViewItem RowOfSpec(Spec s)
    {
      foreach (ListViewItem it in lvModels.Items) if (it.Tag == s) return it;
      return null;
    }

    private void DeleteModel()
    {
      if (lvModels.SelectedItems.Count == 0) return;
      Spec s = (Spec)lvModels.SelectedItems[0].Tag;
      if (MessageBox.Show("Delete model " + s.Id + "?\n(new row disappears on Save + apply)",
        "Strata Manager", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
      string id = s.Id;
      foreach (ListViewItem git in lvGroups.Items) {
        GData gd = git.Tag as GData;
        if (gd == null) continue;
        gd.Ids.RemoveAll(delegate(string x) { return x == id; });
        if (gd.Default == id) gd.Default = gd.Ids.Count > 0 ? gd.Ids[0] : "";
        git.SubItems[1].Text = gd.Default;
        git.SubItems[2].Text = gd.Ids.Count + " models";
      }
      lvModels.Items.Remove(lvModels.SelectedItems[0]);
      Status("model removed (press Save + apply)", false);
    }

    private Spec FindPresetRow(string preset)
    {
      foreach (ListViewItem it in lvModels.Items) {
        Spec s = it.Tag as Spec;
        if (s != null && string.Equals(s.Preset, preset, StringComparison.OrdinalIgnoreCase)) return s;
      }
      return null;
    }

    private string UniqueModelId(string candidate)
    {
      string c = candidate; int n = 2;
      while (FindSpecRow(c) != null) c = candidate + n++;
      return c;
    }

    private string UniquePresetSlug(string candidate)
    {
      string c = candidate; int n = 2;
      while (FindPresetRow(c) != null) c = candidate + n++;
      return c;
    }

    // a duplicated model gets its own launch profile: the copied launch list
    // must not keep pointing at the source's --save-preset slug
    private static List<string> RenamePresetInLaunch(List<string> launch, string oldSlug, string newSlug)
    {
      List<string> res = launch != null ? new List<string>(launch) : new List<string>();
      for (int i = 0; i < res.Count; i++) {
        string t = res[i];
        if ((t == "--save-preset" || t == "--preset") && i + 1 < res.Count) {
          if (string.Equals(res[i + 1], oldSlug, StringComparison.OrdinalIgnoreCase)) res[i + 1] = newSlug;
          i++;
        } else if (t.StartsWith("--save-preset=", StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(t.Substring(14), oldSlug, StringComparison.OrdinalIgnoreCase)) {
          res[i] = "--save-preset=" + newSlug;
        } else if (t.StartsWith("--preset=", StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(t.Substring(9), oldSlug, StringComparison.OrdinalIgnoreCase)) {
          res[i] = "--preset=" + newSlug;
        }
      }
      return res;
    }

    private void AddToGroups(string sourceId, string newId)
    {
      foreach (ListViewItem git in lvGroups.Items) {
        GData gd = git.Tag as GData;
        if (gd == null || !gd.Ids.Contains(sourceId)) continue;
        if (!gd.Ids.Contains(newId)) gd.Ids.Add(newId);
        FillGroupRow(git, gd);
      }
    }

    // model add/edit dialog; when clone=true the source stays untouched and a new
    // model is added with a copy of its fields AND its launch args list
    private void ModelDialog(Spec src, bool clone)
    {
      bool isNew = src == null;
      bool isClone = clone && src != null;
      Spec s = new Spec();
      string cloneFromId = null;
      List<string> copiedLaunch = null;
      if (isNew) {
        s.Canonical = "qwen3.8-flash-next-gyro-gyro-m";
        s.Context = 131072;
        s.Name = "new model";
      } else {
        s.Id = src.Id; s.Preset = src.Preset; s.Canonical = src.Canonical; s.Name = src.Name;
        s.Context = src.Context; s.Image = src.Image; s.Clock = src.Clock;
        if (isClone) {
          cloneFromId = src.Id;
          s.Id = UniqueModelId(src.Id + "-copy");
          s.Preset = UniquePresetSlug(src.Preset + "-copy");
          s.Name = src.Name + " (copy)";
          copiedLaunch = src.Launch != null ? new List<string>(src.Launch) : new List<string>();
        }
      }

      Form f = DialogFrame("Model", 620, 330);
      TextBox tbId = MakeBox(); tbId.Width = 420;
      TextBox tbPreset = MakeBox(); tbPreset.Width = 420;
      TextBox tbCanon = MakeBox(); tbCanon.Width = 420;
      TextBox tbName = MakeBox(); tbName.Width = 420;
      NumericUpDown numCtx = MakeNum(1024, 1048576); numCtx.Width = 140;
      CheckBox cbImg = MakeCheck("image input");
      CheckBox cbClock = MakeCheck("clock lock");
      AddDialogRow(f, "id (used in opencode.json)", tbId);
      AddDialogRow(f, "preset slug", tbPreset);
      AddDialogRow(f, "canonical engine id", tbCanon);
      AddDialogRow(f, "display name", tbName);
      AddDialogRow(f, "context tokens", numCtx);
      AddDialogRow(f, "", cbImg);
      AddDialogRow(f, "", cbClock);

      tbId.Text = s.Id; tbPreset.Text = s.Preset; tbCanon.Text = s.Canonical;
      tbName.Text = s.Name; numCtx.Value = ClampNum(numCtx, s.Context > 0 ? s.Context : 131072);
      cbImg.Checked = s.Image; cbClock.Checked = s.Clock;

      if (f.ShowDialog(this) != DialogResult.OK) return;
      if (tbId.Text.Trim().Length == 0 || tbPreset.Text.Trim().Length == 0 || tbCanon.Text.Trim().Length == 0) {
        Status("id / preset / canonical must be filled", true);
        return;
      }

      if (isNew || isClone) {
        Spec s2 = new Spec();
        s2.Id = tbId.Text.Trim(); s2.Preset = tbPreset.Text.Trim(); s2.Canonical = tbCanon.Text.Trim();
        s2.Name = tbName.Text.Trim(); if (s2.Name.Length == 0) s2.Name = s2.Id;
        s2.Context = (int)numCtx.Value; s2.Image = cbImg.Checked; s2.Clock = cbClock.Checked;
        if (FindSpecRow(s2.Id) != null) { Status("id already exists: " + s2.Id, true); return; }
        Spec slugOwner = FindPresetRow(s2.Preset);
        if (slugOwner != null) { Status("preset slug already used by " + slugOwner.Id + ": " + s2.Preset, true); return; }
        if (isClone) {
          s2.Launch = RenamePresetInLaunch(copiedLaunch, src.Preset, s2.Preset);
          AddModelRow(s2);
          AddToGroups(cloneFromId, s2.Id);
          Status("model copied with launch args (press Save + apply)", false);
        } else {
          AddModelRow(s2);
          Status("model added (press Save + apply)", false);
        }
        return;
      }

      Spec other = FindSpecRow(tbId.Text.Trim());
      if (other != null && !ReferenceEquals(other, src)) { Status("id already exists: " + tbId.Text.Trim(), true); return; }
      Spec slugTaken = FindPresetRow(tbPreset.Text.Trim());
      if (slugTaken != null && !ReferenceEquals(slugTaken, src)) { Status("preset slug already used by " + slugTaken.Id + ": " + tbPreset.Text.Trim(), true); return; }
      string oldId = src.Id;
      string oldPreset = src.Preset;
      src.Id = tbId.Text.Trim(); src.Preset = tbPreset.Text.Trim(); src.Canonical = tbCanon.Text.Trim();
      src.Name = tbName.Text.Trim(); if (src.Name.Length == 0) src.Name = src.Id;
      src.Context = (int)numCtx.Value; src.Image = cbImg.Checked; src.Clock = cbClock.Checked;
      if (oldId != src.Id) RenameInGroups(oldId, src.Id);
      if (!string.Equals(oldPreset, src.Preset, StringComparison.OrdinalIgnoreCase) && src.Launch != null)
        src.Launch = RenamePresetInLaunch(src.Launch, oldPreset, src.Preset);
      FillModelRow(RowOfSpec(src), src);
      Status("model updated (press Save + apply)", false);
    }

    private void RenameInGroups(string oldId, string newId)
    {
      foreach (ListViewItem git in lvGroups.Items) {
        GData gd = git.Tag as GData;
        if (gd == null) continue;
        for (int i = 0; i < gd.Ids.Count; i++) if (gd.Ids[i] == oldId) gd.Ids[i] = newId;
        if (gd.Default == oldId) gd.Default = newId;
        git.SubItems[1].Text = gd.Default;
        git.SubItems[2].Text = gd.Ids.Count + " models";
      }
    }

    // ---------- Groups tab ----------------------------------------------------

    private Control BuildGroupsPanel()
    {
      lvGroups.View = View.Details;
      lvGroups.FullRowSelect = true;
      lvGroups.MultiSelect = false;
      lvGroups.HideSelection = true;
      lvGroups.Dock = DockStyle.Fill;
      lvGroups.BackColor = Card;
      lvGroups.ForeColor = Fg;
      lvGroups.Columns.Add("name", 180);
      lvGroups.Columns.Add("default", 190);
      lvGroups.Columns.Add("items", 70);
      lvGroups.Columns.Add("models", 410);

      FlowLayoutPanel side = new FlowLayoutPanel();
      side.FlowDirection = FlowDirection.TopDown;
      side.Dock = DockStyle.Right;
      side.Width = 120;
      side.WrapContents = false;
      side.Padding = new Padding(6, 6, 0, 0);
      Button bAdd = MakeBtn("Add", 100, Accent);
      Button bEdit = MakeBtn("Edit", 100, Fg);
      Button bClone = MakeBtn("Duplicate", 100, Fg);
      Button bDel = MakeBtn("Delete", 100, Err);
      bAdd.Click += delegate(object s, EventArgs e) { GroupDialog(null, false); };
      bEdit.Click += delegate(object s, EventArgs e) {
        if (lvGroups.SelectedItems.Count > 0 && lvGroups.SelectedItems[0].Tag is GData) GroupDialog((GData)lvGroups.SelectedItems[0].Tag, false);
      };
      bClone.Click += delegate(object s, EventArgs e) {
        if (lvGroups.SelectedItems.Count > 0 && lvGroups.SelectedItems[0].Tag is GData) GroupDialog((GData)lvGroups.SelectedItems[0].Tag, true);
      };
      bDel.Click += delegate(object s, EventArgs e) {
        if (lvGroups.SelectedItems.Count == 0) return;
        if (MessageBox.Show("Delete this group?", "Strata Manager", MessageBoxButtons.OKCancel,
          MessageBoxIcon.Question) != DialogResult.OK) return;
        lvGroups.Items.Remove(lvGroups.SelectedItems[0]);
      };
      side.Controls.Add(bAdd);
      side.Controls.Add(bEdit);
      side.Controls.Add(bClone);
      side.Controls.Add(bDel);

      Panel p = new Panel();
      p.Dock = DockStyle.Fill;
      p.Controls.Add(lvGroups);
      p.Controls.Add(side);
      return p;
    }

    private string UniqueGroupName(string candidate)
    {
      string c = candidate; int n = 2;
      while (true) {
        bool taken = false;
        foreach (ListViewItem git in lvGroups.Items) {
          GData gd = git.Tag as GData;
          if (gd != null && string.Equals(gd.Name, c, StringComparison.OrdinalIgnoreCase)) { taken = true; break; }
        }
        if (!taken) return c;
        c = candidate + n++;
      }
    }

    private void AddGroupRow(GData gd)
    {
      ListViewItem it = new ListViewItem();
      for (int i = 0; i < 4; i++) it.SubItems.Add("");
      it.Tag = gd;
      FillGroupRow(it, gd);
      lvGroups.Items.Add(it);
    }

    private void FillGroupRow(ListViewItem it, GData gd)
    {
      it.Text = gd.Name;
      it.SubItems[1].Text = gd.Default;
      it.SubItems[2].Text = gd.Ids.Count.ToString(CultureInfo.InvariantCulture);
      string joined = "";
      for (int i = 0; i < gd.Ids.Count; i++) { if (i > 0) joined += ", "; joined += gd.Ids[i]; }
      it.SubItems[3].Text = joined;
    }

    private void GroupDialog(GData src, bool clone)
    {
      bool isNew = src == null;
      bool isClone = clone && src != null;
      GData gd = new GData();
      if (src != null) {
        gd.Name = src.Name; gd.Default = src.Default; gd.Ids = new List<string>(src.Ids);
      }
      if (isClone) gd.Name = UniqueGroupName(src.Name + " (copy)");

      Form f = DialogFrame("Group", 620, 430);
      TextBox tbName = MakeBox(); tbName.Width = 300;
      ComboBox cmbDef = new ComboBox();
      cmbDef.DropDownStyle = ComboBoxStyle.DropDownList;
      cmbDef.Width = 300;
      cmbDef.ForeColor = Fg; cmbDef.BackColor = Card; cmbDef.FlatStyle = FlatStyle.Flat;
      CheckedListBox clb = new CheckedListBox();
      clb.CheckOnClick = true;
      clb.Width = 440; clb.Height = 220;
      clb.ForeColor = Fg; clb.BackColor = Card;
      AddDialogRow(f, "group name", tbName);
      AddDialogRow(f, "default model", cmbDef);
      AddDialogRow(f, "models (checked)", clb);

      tbName.Text = gd.Name;
      foreach (ListViewItem it in lvModels.Items) {
        Spec s = it.Tag as Spec;
        if (s == null) continue;
        clb.Items.Add(s.Id);
        cmbDef.Items.Add(s.Id);
      }
      for (int i = 0; i < clb.Items.Count; i++)
        if (gd.Ids.Contains((string)clb.Items[i])) clb.SetItemChecked(i, true);

      if (f.ShowDialog(this) != DialogResult.OK) return;
      string name = tbName.Text.Trim();
      if (name.Length == 0) { Status("group name must be filled", true); return; }
      List<string> ids = new List<string>();
      foreach (object o in clb.CheckedItems) ids.Add((string)o);
      if (ids.Count == 0) { Status("pick at least one model", true); return; }
      string def = cmbDef.SelectedItem != null ? (string)cmbDef.SelectedItem : "";
      if (def.Length == 0 || !ids.Contains(def)) def = ids[0];

      if (isNew || isClone) {
        GData n = new GData();
        n.Name = name; n.Default = def; n.Ids = ids;
        AddGroupRow(n);
        Status(isClone ? "group copied (press Save + apply)" : "group added (press Save + apply)", false);
      } else if (src != null) {
        src.Name = name; src.Default = def; src.Ids = ids;
        FillGroupRow(FindGroupRow(src), src);
        Status("group updated (press Save + apply)", false);
      }
    }

    private ListViewItem FindGroupRow(GData gd)
    {
      foreach (ListViewItem it in lvGroups.Items) if (it.Tag == gd) return it;
      return null;
    }

    // ---------- Profiles tab --------------------------------------------------

    private Control BuildProfilesPanel()
    {
      Panel p = new Panel();
      p.Dock = DockStyle.Fill;

      ComboBox cmb = cmbProfiles;
      cmb.DropDownStyle = ComboBoxStyle.DropDownList;
      cmb.Width = 280;
      cmb.BackColor = Card; cmb.ForeColor = Fg; cmb.FlatStyle = FlatStyle.Flat;
      cmb.Location = new Point(16, 70);

      Button bSaveAs = MakeBtn("Save current as...", 150, Accent);
      Button bLoad = MakeBtn("Apply profile", 120, Fg);
      Button bDelete = MakeBtn("Delete", 90, Err);
      Label note = new Label();
      note.ForeColor = Muted;
      note.AutoSize = true;
      note.Text = "A profile is a full snapshot of router.json + groups.json,\nstored in manager\\profiles\\<name>.json.\n\n" +
        "\"Save current as...\" stores the configuration currently on disk\n" +
        "(recently saved via Save + apply).";
      note.Location = new Point(16, 14);
      note.MaximumSize = new Size(620, 0);

      bSaveAs.Location = new Point(16, 104);
      bLoad.Location = new Point(176, 104);
      bDelete.Location = new Point(306, 104);
      bSaveAs.Click += delegate(object s, EventArgs e) { ProfileSaveAs(); };
      bLoad.Click += delegate(object s, EventArgs e) { ProfileLoad(); };
      bDelete.Click += delegate(object s, EventArgs e) { ProfileDelete(); };

      p.Controls.Add(note);
      p.Controls.Add(cmb);
      p.Controls.Add(bSaveAs);
      p.Controls.Add(bLoad);
      p.Controls.Add(bDelete);
      return p;
    }

    private void RefreshProfiles()
    {
      string cur = cmbProfiles.Text;
      cmbProfiles.Items.Clear();
      foreach (string s in mgr.ProfileNames()) cmbProfiles.Items.Add(s);
      if (cmbProfiles.Items.Count > 0) cmbProfiles.SelectedIndex = 0;
      if (cur.Length > 0) {
        foreach (object o in cmbProfiles.Items) if ((string)o == cur) { cmbProfiles.SelectedItem = o; break; }
      }
    }

    private string SelectedProfile()
    {
      return cmbProfiles.SelectedItem != null ? (string)cmbProfiles.SelectedItem : "";
    }

    private void ProfileSaveAs()
    {
      Form f = DialogFrame("Save profile", 480, 150);
      TextBox tbName = MakeBox(); tbName.Width = 300;
      AddDialogRow(f, "profile name", tbName);
      if (f.ShowDialog(this) != DialogResult.OK) return;
      string err = mgr.SaveProfile(tbName.Text);
      if (err.Length > 0) { Status(err, true); return; }
      RefreshProfiles();
      // reselect saved name
      foreach (object o in cmbProfiles.Items) if ((string)o == Profiles.CleanName(tbName.Text)) { cmbProfiles.SelectedItem = o; break; }
      Status("profile saved", false);
    }

    private void ProfileLoad()
    {
      string name = SelectedProfile();
      if (name.Length == 0) { Status("no profile selected", true); return; }
      if (MessageBox.Show("Overwrite router.json/groups.json with profile \"" + name +
        "\"?\n(backups stay in router.json.bak / groups.json.bak)",
        "Strata Manager", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
      string err = mgr.LoadProfile(name);
      if (err.Length > 0) { Status(err, true); return; }
      LoadFromCfg();
      Status("profile applied: " + name, false);
    }

    private void ProfileDelete()
    {
      string name = SelectedProfile();
      if (name.Length == 0) { Status("no profile selected", true); return; }
      if (MessageBox.Show("Delete profile \"" + name + "\"?", "Strata Manager",
        MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
      string err = mgr.DeleteProfile(name);
      if (err.Length > 0) { Status(err, true); return; }
      RefreshProfiles();
      Status("profile deleted", false);
    }

    // ---------- load / build / apply -----------------------------------------

    private void LoadFromCfg()
    {
      Config c = mgr.Cfg;
      numPublic.Value = ClampNum(numPublic, c.PublicPort);
      numEngine.Value = ClampNum(numEngine, c.EnginePort);
      numSwap.Value = ClampNum(numSwap, c.SwapTimeoutSeconds);
      numStatus.Value = ClampNum(numStatus, c.StatusPollMs);
      numMetrics.Value = ClampNum(numMetrics, c.MetricsPollMs);
      numGpu.Value = ClampNum(numGpu, c.GpuPollMs);
      chkIdleG.Checked = mgr.IdleOn;
      numIdleG.Value = ClampNum(numIdleG, mgr.IdleMin);
      numIdleG.Enabled = chkIdleG.Checked;
      chkWarmG.Checked = c.WarmupOnLoad;
      numWarmG.Value = ClampNum(numWarmG, c.WarmupMaxTokens);
      numWarmPrefillG.Value = ClampNum(numWarmPrefillG, c.WarmupPrefillTokens);
      numWarmG.Enabled = chkWarmG.Checked;
      numWarmPrefillG.Enabled = chkWarmG.Checked;
      tbStrata.Text = c.StrataCmd;
      tbKey.Text = c.ApiKeyFile;
      tbWork.Text = c.WorkDir;
      tbDash.Text = c.DashboardUrl;
      tbLog.Text = c.LogFile;
      tbClockTask.Text = c.ClockTask;
      tbClockArgs.Text = c.ClockArgs;
      tbClockScript.Text = c.ClockScript;

      lvModels.BeginUpdate();
      lvModels.Items.Clear();
      foreach (Spec s in c.Models) AddModelRow(s);
      lvModels.EndUpdate();

      lvGroups.BeginUpdate();
      lvGroups.Items.Clear();
      foreach (Group g in mgr.Groups) {
        GData gd = new GData();
        gd.Name = g.Name;
        gd.Default = g.Default;
        foreach (Spec s in g.Items) gd.Ids.Add(s.Id);
        AddGroupRow(gd);
      }
      lvGroups.EndUpdate();
      Status("", false);
    }

    // builds a Config + groups from the current form state; returns "" on success
    private string BuildConfig(out Config nc)
    {
      nc = new Config();
      Config c = mgr.Cfg;
      nc.SourcePath = c.SourcePath;
      nc.ManagerDir = c.ManagerDir;
      nc.GroupsFile = c.GroupsFile;
      nc.ConfigProfile = c.ConfigProfile;
      nc.PublicPort = (int)numPublic.Value;
      nc.EnginePort = (int)numEngine.Value;
      nc.SwapTimeoutSeconds = (int)numSwap.Value;
      nc.QueueTimeoutSeconds = c.QueueTimeoutSeconds;
      nc.StatusPollMs = (int)numStatus.Value;
      nc.MetricsPollMs = (int)numMetrics.Value;
      nc.GpuPollMs = (int)numGpu.Value;
      nc.IdleEnabled = chkIdleG.Checked;
      nc.IdleMinutes = (int)numIdleG.Value;
      nc.WarmupOnLoad = chkWarmG.Checked;
      nc.WarmupMaxTokens = (int)numWarmG.Value;
      nc.WarmupPrefillTokens = (int)numWarmPrefillG.Value;
      nc.WarmupPrompt = c.WarmupPrompt;
      nc.WarmupTimeoutSeconds = c.WarmupTimeoutSeconds;
      nc.StrataCmd = tbStrata.Text.Trim();
      nc.ApiKeyFile = tbKey.Text.Trim();
      nc.WorkDir = tbWork.Text.Trim();
      nc.DashboardUrl = tbDash.Text.Trim();
      nc.LogFile = tbLog.Text.Trim();
      nc.ClockTask = tbClockTask.Text.Trim();
      nc.ClockArgs = tbClockArgs.Text.Trim();
      nc.ClockScript = tbClockScript.Text.Trim();

      List<Spec> specs = new List<Spec>();
      HashSet<string> ids = new HashSet<string>();
      HashSet<string> presets = new HashSet<string>();
      foreach (ListViewItem it in lvModels.Items) {
        Spec s = it.Tag as Spec;
        if (s == null) continue;
        if (s.Id.Length == 0) return "model with empty id";
        if (s.Preset.Length == 0 || s.Canonical.Length == 0) return "model " + s.Id + ": preset/canonical empty";
        if (!ids.Add(s.Id)) return "duplicate model id: " + s.Id;
        if (!presets.Add(s.Preset)) return "duplicate preset: " + s.Id + " -> " + s.Preset;
        specs.Add(s);
      }
      if (specs.Count == 0) return "at least one model is required";
      nc.Models = specs;

      Dictionary<string, string> cd = new Dictionary<string, string>();
      foreach (KeyValuePair<string, string> kv in c.CanonicalDefault) cd[kv.Key] = kv.Value;
      nc.CanonicalDefault = cd;

      List<Group> groups = new List<Group>();
      HashSet<string> names = new HashSet<string>();
      foreach (ListViewItem it in lvGroups.Items) {
        GData gd = it.Tag as GData;
        if (gd == null) continue;
        if (gd.Name.Trim().Length == 0) return "group with empty name";
        if (!names.Add(gd.Name)) return "duplicate group name: " + gd.Name;
        Group g = new Group();
        g.Name = gd.Name.Trim();
        foreach (string id in gd.Ids) {
          Spec s = FindSpecRow(id);
          if (s != null) g.Items.Add(s);
        }
        if (g.Items.Count == 0) continue;
        g.Default = g.Items[0].Id;
        foreach (Spec s in g.Items) if (s.Id == gd.Default) g.Default = s.Id;
        groups.Add(g);
      }
      if (groups.Count == 0) return "at least one non-empty group is required";
      nc.LoadedGroups = groups;
      return "";
    }

    private void Apply()
    {
      Config nc;
      string vErr = BuildConfig(out nc);
      if (vErr.Length > 0) { Status(vErr, true); return; }
      try {
        Loader.SaveConfig(nc);
        Loader.SaveGroups(nc);
      } catch (Exception e) {
        Status("write failed: " + e.Message, true);
        return;
      }
      string warn = mgr.ApplyConfig(nc);
      Status(warn.Length > 0 ? warn : "saved router.json + groups.json, applied to running manager", false);
    }

    private void ReloadFromDisk()
    {
      string err = mgr.ReloadFromDisk();
      if (err.Length > 0) { Status(err, true); return; }
      LoadFromCfg();
      Status("reloaded from router.json + groups.json", false);
    }

    // ---------- tiny dialog helpers -------------------------------------------

    // fixed-size dialog: Tag holds the 2-column form grid, bottom strip has OK/Cancel
    private Form DialogFrame(string title, int width, int height)
    {
      Form f = new Form();
      f.Text = "Strata Manager — " + title;
      f.BackColor = Bg;
      f.ForeColor = Fg;
      f.FormBorderStyle = FormBorderStyle.FixedDialog;
      f.MinimizeBox = false;
      f.MaximizeBox = false;
      f.StartPosition = FormStartPosition.CenterParent;
      f.ClientSize = new Size(width, height);
      f.Font = new Font("Segoe UI", 8.5f);

      TableLayoutPanel grid = new TableLayoutPanel();
      grid.Dock = DockStyle.Fill;
      grid.ColumnCount = 2;
      grid.Padding = new Padding(10, 8, 10, 4);
      grid.BackColor = Bg;
      grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 190));
      grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
      f.Controls.Add(grid);
      f.Tag = grid;

      FlowLayoutPanel bottom = new FlowLayoutPanel();
      bottom.Dock = DockStyle.Bottom;
      bottom.Height = 40;
      bottom.Padding = new Padding(10, 4, 0, 0);
      bottom.BackColor = Bg;
      bottom.WrapContents = false;
      Button ok = MakeBtn("OK", 90, Accent);
      Button cancel = MakeBtn("Cancel", 90, Muted);
      ok.DialogResult = DialogResult.OK;
      cancel.DialogResult = DialogResult.Cancel;
      ok.Size = cancel.Size = new Size(90, 28);
      bottom.Controls.Add(ok);
      bottom.Controls.Add(cancel);
      f.AcceptButton = ok;
      f.CancelButton = cancel;
      f.Controls.Add(bottom); // higher index than grid -> docked first, grid fills the rest
      return f;
    }

    private void AddDialogRow(Form f, string label, Control c)
    {
      TableLayoutPanel grid = f.Tag as TableLayoutPanel;
      if (grid == null) return;
      Label l = new Label();
      l.Text = label;
      l.ForeColor = Muted;
      l.AutoSize = false;
      l.Dock = DockStyle.Fill;
      l.TextAlign = ContentAlignment.MiddleLeft;
      int row = grid.RowCount;
      grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));
      grid.Controls.Add(l, 0, row);
      grid.Controls.Add(c, 1, row);
      grid.RowCount++;
    }
  }
}

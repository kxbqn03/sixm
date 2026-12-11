// SixM-Manager: a small Windows window over sixm-server's control channel
// (127.0.0.1 JSON lines) and its server.toml: start/stop, players, kick, ban,
// max players, password, port, world, save, backups.
//
// Build (no SDK needed):
//   csc /target:winexe /out:SixM-Manager.exe /codepage:65001 ^
//       /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll ^
//       SixM-Manager.cs
//
// Put the exe beside sixm-server.exe and server.toml. The server icon's
// arguments are read from manager.json when there is one:
//   { "dir": "D:\\sixm-server", "exe": "sixm-server.exe", "log": "server-out.log" }

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

static class Ctl
{
    public static Dictionary<string, object> Send(string host, int port, string token, string cmd, Dictionary<string, object> extra, int timeoutMs = 4000)
    {
        var req = new Dictionary<string, object> { { "id", (int)(DateTime.UtcNow.Ticks % 100000) }, { "cmd", cmd } };
        if (token.Length > 0) req["token"] = token;
        if (extra != null) foreach (var kv in extra) req[kv.Key] = kv.Value;
        string line = new JavaScriptSerializer().Serialize(req) + "\n";
        using (var c = new TcpClient())
        {
            var ar = c.BeginConnect(host, port, null, null);
            if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) throw new Exception("连接控制端口超时（服务器在跑吗？control 开了吗？）");
            c.EndConnect(ar);
            c.ReceiveTimeout = timeoutMs;
            var s = c.GetStream();
            var bytes = Encoding.UTF8.GetBytes(line);
            s.Write(bytes, 0, bytes.Length);
            var sb = new StringBuilder();
            var buf = new byte[65536];
            while (true)
            {
                int n = s.Read(buf, 0, buf.Length);
                if (n <= 0) break;
                sb.Append(Encoding.UTF8.GetString(buf, 0, n));
                if (sb.ToString().Contains("\n")) break;
            }
            var text = sb.ToString().Trim();
            if (text.Length == 0) throw new Exception("控制端口没有回答");
            return new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(text);
        }
    }

    public static bool Ok(Dictionary<string, object> r) { object v; return r != null && r.TryGetValue("ok", out v) && v is bool && (bool)v; }
    public static string Error(Dictionary<string, object> r)
    {
        object v;
        return r != null && r.TryGetValue("error", out v) ? Convert.ToString(v) : "未知错误";
    }
    public static object Result(Dictionary<string, object> r)
    {
        object v;
        if (r != null && r.TryGetValue("result", out v)) return v;
        return null;
    }
}

class Toml
{
    public readonly List<string> Lines = new List<string>();
    public string Path;

    public static Toml Load(string path)
    {
        var t = new Toml { Path = path };
        if (File.Exists(path)) t.Lines.AddRange(File.ReadAllLines(path));
        return t;
    }

    public string Get(string key)
    {
        var re = new Regex(@"^\s*" + Regex.Escape(key) + @"\s*=\s*(.*)$");
        foreach (var l in Lines)
        {
            var m = re.Match(l);
            if (m.Success) return m.Groups[1].Value.Trim().Trim('"');
        }
        return null;
    }

    public void Set(string key, string value, string comment)
    {
        var re = new Regex(@"^\s*" + Regex.Escape(key) + @"\s*=");
        string line = key + " = \"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        for (int i = 0; i < Lines.Count; i++)
        {
            var m = re.Match(Lines[i]);
            if (m.Success)
            {
                // Keep a trailing # comment from the old line.
                int hash = Lines[i].IndexOf('#');
                Lines[i] = line + (hash > 0 ? "  " + Lines[i].Substring(hash) : "");
                return;
            }
        }
        if (comment != null) Lines.Add("# " + comment);
        Lines.Add(line);
    }

    public void SetNumber(string key, int value)
    {
        var re = new Regex(@"^\s*" + Regex.Escape(key) + @"\s*=");
        for (int i = 0; i < Lines.Count; i++)
        {
            if (re.IsMatch(Lines[i])) { Lines[i] = key + " = " + value; return; }
        }
        Lines.Add(key + " = " + value);
    }

    public void Save() { File.WriteAllText(Path, string.Join("\r\n", Lines.ToArray()) + "\r\n"); }
}

public class Manager : Form
{
    readonly string dir;
    readonly string exeName;
    string Token = "";
    int ControlPort = 30121;
    string ControlHost = "127.0.0.1";
    Process proc;

    TextBox log;
    Label status;
    TextBox bindBox, passwordBox;
    NumericUpDown maxBox;
    ListView players;
    ListBox bans;
    TextBox timeBox, weatherBox, sayBox;
    CheckBox ambientBox;
    TabControl tabs;
    System.Windows.Forms.Timer poll;
    bool polling;

    public Manager()
    {
        dir = AppDomain.CurrentDomain.BaseDirectory;
        exeName = "sixm-server.exe";
        var cfg = System.IO.Path.Combine(dir, "manager.json");
        if (File.Exists(cfg))
        {
            try
            {
                var j = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(cfg));
                if (j.ContainsKey("dir")) dir = Convert.ToString(j["dir"]);
                if (j.ContainsKey("exe")) exeName = Convert.ToString(j["exe"]);
            }
            catch { }
        }

        Text = "SixM 管理器 — " + dir;
        Width = 940; Height = 700; StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Microsoft YaHei UI", 9f);
        MinimumSize = new Size(820, 600);

        var top = new Panel { Dock = DockStyle.Top, Height = 44 };
        var start = new Button { Text = "启动服务器", Left = 10, Top = 8, Width = 110, Height = 28 };
        var stop = new Button { Text = "停止", Left = 126, Top = 8, Width = 70, Height = 28 };
        var reload = new Button { Text = "读取配置", Left = 202, Top = 8, Width = 90, Height = 28 };
        var openDir = new Button { Text = "打开目录", Left = 298, Top = 8, Width = 90, Height = 28 };
        var copyJoin = new Button { Text = "复制加入地址", Left = 394, Top = 8, Width = 110, Height = 28 };
        start.Click += (s, e) => StartServer();
        stop.Click += (s, e) => StopServer();
        reload.Click += (s, e) => LoadSettings();
        openDir.Click += (s, e) => { try { Process.Start("explorer.exe", dir); } catch { } };
        copyJoin.Click += (s, e) => CopyJoin();
        top.Controls.AddRange(new Control[] { start, stop, reload, openDir, copyJoin });

        status = new Label { Dock = DockStyle.Top, Height = 24, Text = "未连接", Padding = new Padding(10, 4, 0, 0), ForeColor = Color.DimGray };

        tabs = new TabControl { Dock = DockStyle.Fill };

        // ---- 服务器 ----
        var tabServer = new TabPage("服务器");
        var g1 = new GroupBox { Text = "网络与人数", Left = 12, Top = 8, Width = 430, Height = 200 };
        g1.Controls.Add(new Label { Text = "监听地址（UDP）", Left = 14, Top = 28, Width = 120 });
        bindBox = new TextBox { Left = 140, Top = 24, Width = 260 };
        g1.Controls.Add(bindBox);
        g1.Controls.Add(new Label { Text = "人数上限", Left = 14, Top = 62, Width = 120 });
        maxBox = new NumericUpDown { Left = 140, Top = 58, Width = 80, Minimum = 1, Maximum = 512, Value = 32 };
        g1.Controls.Add(maxBox);
        var applyMax = new Button { Text = "热改（不重启）", Left = 232, Top = 56, Width = 120, Height = 26 };
        applyMax.Click += (s, e) => HotMax();
        g1.Controls.Add(applyMax);
        g1.Controls.Add(new Label { Text = "房间密码", Left = 14, Top = 96, Width = 120 });
        passwordBox = new TextBox { Left = 140, Top = 92, Width = 160, UseSystemPasswordChar = true };
        g1.Controls.Add(passwordBox);
        var applyPw = new Button { Text = "立即生效", Left = 308, Top = 90, Width = 92, Height = 26 };
        applyPw.Click += (s, e) => HotPassword();
        g1.Controls.Add(applyPw);
        var note = new Label { Left = 14, Top = 130, Width = 400, Height = 58, ForeColor = Color.DimGray, Text = "密码改完写入 server.toml；「立即生效」让在线玩家保留、新加入需密码。\n客户端加入：connect <地址> <密码>" };
        g1.Controls.Add(note);

        var g2 = new GroupBox { Text = "本机控制通道（管理器用，只监听 127.0.0.1）", Left = 12, Top = 216, Width = 430, Height = 120 };
        g2.Controls.Add(new Label { Text = "control 地址", Left = 14, Top = 28, Width = 100 });
        g2.Controls.Add(new Label { Name = "ctlLabel", Left = 120, Top = 28, Width = 290, Text = "-" });
        g2.Controls.Add(new Label { Text = "token", Left = 14, Top = 58, Width = 100 });
        g2.Controls.Add(new Label { Name = "tokLabel", Left = 120, Top = 58, Width = 290, Text = "(control.token)" });
        var g2note = new Label { Left = 14, Top = 88, Width = 400, Height = 24, ForeColor = Color.DimGray, Text = "端口/密码改动若要换监听端口，需重启服务器（下方按钮）。" };
        g2.Controls.Add(g2note);
        var restart = new Button { Text = "保存并重启服务器", Left = 12, Top = 346, Width = 160, Height = 30 };
        restart.Click += (s, e) => SaveAndRestart();
        var saveOnly = new Button { Text = "只写入 server.toml", Left = 180, Top = 346, Width = 150, Height = 30 };
        saveOnly.Click += (s, e) => SaveSettings(false);
        tabServer.Controls.AddRange(new Control[] { g1, g2, restart, saveOnly });

        // ---- 玩家 ----
        var tabPlayers = new TabPage("玩家");
        players = new ListView { Left = 12, Top = 8, Width = 640, Height = 420, View = View.Details, FullRowSelect = true, GridLines = true };
        players.Columns.Add("#", 40);
        players.Columns.Add("名字", 160);
        players.Columns.Add("公钥", 120);
        players.Columns.Add("坐标", 220);
        var refresh = new Button { Text = "刷新", Left = 664, Top = 8, Width = 90, Height = 28 };
        refresh.Click += (s, e) => Poll();
        var kick = new Button { Text = "踢出", Left = 664, Top = 44, Width = 90, Height = 28 };
        kick.Click += (s, e) => Kick();
        var ban = new Button { Text = "封禁并踢出", Left = 664, Top = 80, Width = 90, Height = 28 };
        ban.Click += (s, e) => Ban();
        var banManual = new Button { Text = "按公钥封禁", Left = 664, Top = 116, Width = 90, Height = 28 };
        banManual.Click += (s, e) => BanKey();
        bans = new ListBox { Left = 664, Top = 160, Width = 250, Height = 150 };
        var unban = new Button { Text = "解封选中", Left = 664, Top = 316, Width = 90, Height = 28 };
        unban.Click += (s, e) => Unban();
        var bansRefresh = new Button { Text = "刷新封禁", Left = 760, Top = 316, Width = 90, Height = 28 };
        bansRefresh.Click += (s, e) => LoadBans();
        tabPlayers.Controls.AddRange(new Control[] { players, refresh, kick, ban, banManual, bans, unban, bansRefresh });

        // ---- 世界 ----
        var tabWorld = new TabPage("世界");
        var gw = new GroupBox { Text = "时间、天气、环境（服务器统一）", Left = 12, Top = 8, Width = 430, Height = 190 };
        gw.Controls.Add(new Label { Text = "时间 HH:MM", Left = 14, Top = 30, Width = 100 });
        timeBox = new TextBox { Left = 120, Top = 26, Width = 100, Text = "12:00" };
        gw.Controls.Add(timeBox);
        gw.Controls.Add(new Label { Text = "天气 (rain/smog… 或 hex，空=各自)", Left = 14, Top = 64, Width = 200 });
        weatherBox = new TextBox { Left = 120, Top = 96, Width = 200 };
        gw.Controls.Add(weatherBox);
        ambientBox = new CheckBox { Text = "路人/车流（ambient）", Left = 14, Top = 130, Width = 200, Checked = true };
        gw.Controls.Add(ambientBox);
        var applyWorld = new Button { Text = "应用世界", Left = 330, Top = 24, Width = 90, Height = 28 };
        applyWorld.Click += (s, e) => ApplyWorld();
        gw.Controls.Add(applyWorld);
        var save = new Button { Text = "存档 world-state.json", Left = 12, Top = 210, Width = 180, Height = 30 };
        save.Click += (s, e) => SaveState();
        sayBox = new TextBox { Left = 210, Top = 214, Width = 200 };
        var say = new Button { Text = "广播", Left = 416, Top = 210, Width = 70, Height = 26 };
        say.Click += (s, e) => Say();
        tabWorld.Controls.AddRange(new Control[] { gw, save, sayBox, say });

        log = new TextBox { Dock = DockStyle.Bottom, Multiline = true, ScrollBars = ScrollBars.Vertical, ReadOnly = true, Height = 180, BackColor = Color.FromArgb(24, 24, 24), ForeColor = Color.Gainsboro, Font = new Font("Consolas", 9f) };

        tabs.TabPages.Add(tabServer);
        tabs.TabPages.Add(tabPlayers);
        tabs.TabPages.Add(tabWorld);
        Controls.Add(tabs);
        Controls.Add(log);
        Controls.Add(status);
        Controls.Add(top);

        LoadSettings();
        poll = new System.Windows.Forms.Timer { Interval = 2500 };
        poll.Tick += (s, e) => Poll();
        poll.Start();
        FormClosing += (s, e) => { if (proc != null && !proc.HasExited) { if (MessageBox.Show("服务器还在跑，一起停掉吗？", "退出", MessageBoxButtons.YesNo) == DialogResult.Yes) StopServer(); } };
    }

    // ---------- 配置 ----------
    void LoadSettings()
    {
        var toml = Toml.Load(System.IO.Path.Combine(dir, "server.toml"));
        var bind = toml.Get("bind") ?? "0.0.0.0:30120";
        bindBox.Text = bind;
        var mp = toml.Get("max_players");
        int n;
        maxBox.Value = mp != null && int.TryParse(mp, out n) ? Math.Max(1, Math.Min(512, n)) : 32;
        passwordBox.Text = toml.Get("password") ?? "";
        var ctl = toml.Get("control") ?? "";
        ApplyControl(ctl);
        var l = Controls.Find("ctlLabel", true);
        foreach (var c in l) c.Text = ctl == "" ? "未开启（server.toml 加 control = \"127.0.0.1:30121\"）" : ctl;
        ReadToken();
        Append("配置已读取：" + System.IO.Path.Combine(dir, "server.toml"));
    }

    void ApplyControl(string ctl)
    {
        if (string.IsNullOrWhiteSpace(ctl)) { ControlHost = "127.0.0.1"; ControlPort = 30121; return; }
        var parts = ctl.Split(':');
        ControlHost = parts[0].Trim();
        int p;
        ControlPort = parts.Length > 1 && int.TryParse(parts[1], out p) ? p : 30121;
    }

    void ReadToken()
    {
        var f = System.IO.Path.Combine(dir, "control.token");
        Token = File.Exists(f) ? File.ReadAllText(f).Trim() : "";
        var l = Controls.Find("tokLabel", true);
        foreach (var c in l) c.Text = Token.Length == 0 ? "(还没有 control.token：先启动一次服务器)" : Token.Substring(0, Math.Min(12, Token.Length)) + "…";
    }

    void SaveSettings(bool andRestart)
    {
        try
        {
            var toml = Toml.Load(System.IO.Path.Combine(dir, "server.toml"));
            toml.Set("bind", bindBox.Text.Trim(), null);
            toml.SetNumber("max_players", (int)maxBox.Value);
            if (passwordBox.Text.Trim().Length == 0) toml.Set("password", "", null);
            else toml.Set("password", passwordBox.Text.Trim(), "The password a game must give to join (empty or absent: anyone).");
            if (toml.Get("control") == null) toml.Set("control", "127.0.0.1:30121", "A local control channel for SixM-Manager: JSON lines on this TCP address.");
            toml.Save();
            Append("已写入 server.toml");
            if (andRestart) { StopServer(); Thread.Sleep(600); StartServer(); }
        }
        catch (Exception e) { Append("保存失败：" + e.Message); }
    }

    void SaveAndRestart() { SaveSettings(true); }

    // ---------- 进程 ----------
    void StartServer()
    {
        if (proc != null && !proc.HasExited) { Append("服务器已经在跑"); return; }
        var exe = System.IO.Path.Combine(dir, exeName);
        if (!File.Exists(exe)) { Append("找不到 " + exe + "：把 sixm-server.exe 放到这个目录"); return; }
        var psi = new ProcessStartInfo(exe) { WorkingDirectory = dir, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        try
        {
            proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.OutputDataReceived += (s, e) => { if (e.Data != null) BeginInvoke(new Action(() => Append(e.Data))); };
            proc.ErrorDataReceived += (s, e) => { if (e.Data != null) BeginInvoke(new Action(() => Append(e.Data))); };
            proc.Exited += (s, e) => BeginInvoke(new Action(() => { Append("服务器已退出"); SetStatus(); }));
            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            Append("已启动 " + exeName);
            var t = new Thread(() => { Thread.Sleep(1500); BeginInvoke(new Action(() => { ReadToken(); Poll(); })); }) { IsBackground = true };
            t.Start();
        }
        catch (Exception e) { Append("启动失败：" + e.Message); }
    }

    void StopServer()
    {
        try
        {
            if (proc == null || proc.HasExited) { Append("服务器没在跑"); return; }
            proc.StandardInput.WriteLine("stop");
            if (!proc.WaitForExit(4000)) proc.Kill();
            Append("已停止");
        }
        catch (Exception e) { Append("停止失败：" + e.Message); }
    }

    // ---------- 控制通道 ----------
    object CallRaw(string cmd, Dictionary<string, object> extra)
    {
        if (Token.Length == 0) ReadToken();
        if (Token.Length == 0) throw new Exception("没有 control.token：先在 server.toml 开 control 并启动服务器");
        var r = Ctl.Send(ControlHost, ControlPort, Token, cmd, extra);
        if (!Ctl.Ok(r)) throw new Exception(Ctl.Error(r));
        return Ctl.Result(r);
    }

    Dictionary<string, object> Call(string cmd, Dictionary<string, object> extra)
    {
        var o = CallRaw(cmd, extra);
        var d = o as Dictionary<string, object>;
        if (d == null) d = new Dictionary<string, object>();
        return d;
    }

    List<Dictionary<string, object>> CallList(string cmd)
    {
        var o = CallRaw(cmd, null);
        var list = new List<Dictionary<string, object>>();
        var arr = o as System.Collections.ArrayList;
        if (arr != null)
        {
            foreach (var it in arr)
            {
                var d = it as Dictionary<string, object>;
                if (d != null) list.Add(d);
            }
        }
        return list;
    }

    void Poll()
    {
        if (polling) return;
        polling = true;
        try
        {
            var st = Call("status", null);
            string addr = st.ContainsKey("addr") ? Convert.ToString(st["addr"]) : "?";
            string fps = st.ContainsKey("fingerprint") ? Convert.ToString(st["fingerprint"]) : "";
            int np = st.ContainsKey("players") ? Convert.ToInt32(st["players"]) : 0;
            int mx = st.ContainsKey("max_players") ? Convert.ToInt32(st["max_players"]) : 0;
            bool locked = st.ContainsKey("locked") && st["locked"] is bool && (bool)st["locked"];
            status.Text = string.Format("在线 {0}/{1}    {2}    {3}    {4}", np, mx, addr, locked ? "有密码" : "无密码", fps.Length > 12 ? "证书 " + fps.Substring(0, 12) + "…" : "");
            var list = CallList("players");
            if (tabs.SelectedIndex == 1)
            {
                players.BeginUpdate();
                players.Items.Clear();
                foreach (var p in list)
                {
                    string id = p.ContainsKey("id") ? Convert.ToString(p["id"]) : "";
                    string name = p.ContainsKey("name") ? Convert.ToString(p["name"]) : "";
                    string key = p.ContainsKey("key") ? Convert.ToString(p["key"]) : "";
                    string pos = p.ContainsKey("pos") ? Convert.ToString(p["pos"]) : "";
                    var it = new ListViewItem("#" + id);
                    it.SubItems.Add(name);
                    it.SubItems.Add(key.Length > 12 ? key.Substring(0, 12) : key);
                    it.SubItems.Add(pos);
                    it.Tag = p;
                    players.Items.Add(it);
                }
                players.EndUpdate();
            }
        }
        catch (Exception) { status.Text = "未连接（服务器没跑，或 control 未开）"; }
        finally { polling = false; }
    }

    void HotMax()
    {
        try { var r = Call("maxplayers", new Dictionary<string, object> { { "n", (int)maxBox.Value } }); Append("人数上限：" + Convert.ToString(r["max_players"])); }
        catch (Exception e) { Append("改人数失败：" + e.Message); }
    }

    void HotPassword()
    {
        try
        {
            Call("password", new Dictionary<string, object> { { "password", passwordBox.Text.Trim() } });
            Append(passwordBox.Text.Trim().Length == 0 ? "已取消密码" : "已设置密码（新加入需要）");
        }
        catch (Exception e) { Append("改密码失败：" + e.Message); }
    }

    void Kick()
    {
        if (players.SelectedItems.Count == 0) { Append("先选一个玩家"); return; }
        var id = players.SelectedItems[0].Text.TrimStart('#');
        try { Call("kick", new Dictionary<string, object> { { "who", "#" + id }, { "reason", "kicked by the manager" } }); Append("已踢出 #" + id); }
        catch (Exception e) { Append("踢人失败：" + e.Message); }
    }

    void Ban()
    {
        if (players.SelectedItems.Count == 0) { Append("先选一个玩家"); return; }
        var id = players.SelectedItems[0].Text.TrimStart('#');
        try { Call("ban", new Dictionary<string, object> { { "who", "#" + id }, { "reason", "banned by the manager" } }); Append("已封禁 #" + id); LoadBans(); }
        catch (Exception e) { Append("封禁失败：" + e.Message); }
    }

    void BanKey()
    {
        var key = Prompt("按公钥封禁", "玩家公钥（64 位 hex）：");
        if (string.IsNullOrWhiteSpace(key)) return;
        try { Call("ban", new Dictionary<string, object> { { "who", key.Trim() }, { "reason", "banned by the manager" } }); Append("已封禁 " + key.Trim().Substring(0, 12) + "…"); LoadBans(); }
        catch (Exception e) { Append("封禁失败：" + e.Message); }
    }

    void Unban()
    {
        if (bans.SelectedItem == null) { Append("先在列表里选一条"); return; }
        var key = bans.SelectedItem.ToString().Split(' ')[0];
        try { Call("unban", new Dictionary<string, object> { { "who", key } }); Append("已解封 " + key.Substring(0, Math.Min(12, key.Length))); LoadBans(); }
        catch (Exception e) { Append("解封失败：" + e.Message); }
    }

    void LoadBans()
    {
        try
        {
            var arr = CallList("bans");
            bans.Items.Clear();
            foreach (var b in arr)
            {
                string key = b.ContainsKey("key") ? Convert.ToString(b["key"]) : "";
                string name = b.ContainsKey("name") ? Convert.ToString(b["name"]) : "";
                string reason = b.ContainsKey("reason") ? Convert.ToString(b["reason"]) : "";
                bans.Items.Add(key + "  " + (name == "" ? "-" : name) + "  " + reason);
            }
        }
        catch (Exception e) { Append("读封禁失败：" + e.Message); }
    }

    void ApplyWorld()
    {
        try
        {
            var ex = new Dictionary<string, object>();
            if (timeBox.Text.Trim().Length > 0) ex["time"] = timeBox.Text.Trim();
            if (weatherBox.Text.Trim().Length > 0) ex["weather"] = weatherBox.Text.Trim();
            ex["ambient"] = ambientBox.Checked;
            Call("world", ex);
            Append("世界已更新：" + timeBox.Text.Trim() + " " + weatherBox.Text.Trim());
        }
        catch (Exception e) { Append("改世界失败：" + e.Message); }
    }

    void SaveState()
    {
        try { var r = Call("save", null); Append("已存档：" + Convert.ToString(r["file"])); }
        catch (Exception e) { Append("存档失败：" + e.Message); }
    }

    void Say()
    {
        if (sayBox.Text.Trim().Length == 0) return;
        try { Call("say", new Dictionary<string, object> { { "text", sayBox.Text.Trim() } }); Append("已广播"); }
        catch (Exception e) { Append("广播失败：" + e.Message); }
    }

    void CopyJoin()
    {
        var addr = bindBox.Text.Trim();
        if (addr.StartsWith("0.0.0.0")) addr = "127.0.0.1" + addr.Substring(5);
        var text = "connect " + addr + (passwordBox.Text.Trim().Length > 0 ? " " + passwordBox.Text.Trim() : "");
        try { Clipboard.SetText(text); Append("已复制：" + text); } catch { }
    }

    static string Prompt(string title, string label)
    {
        var f = new Form { Text = title, Width = 480, Height = 150, StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false, Font = new Font("Microsoft YaHei UI", 9f) };
        var l = new Label { Text = label, Left = 12, Top = 14, Width = 440 };
        var t = new TextBox { Left = 12, Top = 40, Width = 440 };
        var ok = new Button { Text = "确定", DialogResult = DialogResult.OK, Left = 300, Top = 72, Width = 70 };
        var no = new Button { Text = "取消", DialogResult = DialogResult.Cancel, Left = 380, Top = 72, Width = 70 };
        f.Controls.AddRange(new Control[] { l, t, ok, no });
        f.AcceptButton = ok; f.CancelButton = no;
        return f.ShowDialog() == DialogResult.OK ? t.Text : null;
    }

    void Append(string line)
    {
        log.AppendText(DateTime.Now.ToString("HH:mm:ss") + "  " + line + "\r\n");
    }

    void SetStatus() { status.Text = "未连接"; }

    [STAThread]
    static void Main()
    {
        try { Application.EnableVisualStyles(); Application.Run(new Manager()); }
        catch (Exception e) { MessageBox.Show(e.ToString(), "SixM 管理器"); }
    }
}

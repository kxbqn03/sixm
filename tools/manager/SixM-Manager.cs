// SixM 控制台 v3 —— 深色控制台界面 + 房间链接（公网 / 内网穿透），压 sixm-server 的控制通道。
//
// 编译（Win10/11 自带 .NET Framework 编译器，C# 5）：
//   csc /target:winexe /out:SixM-Manager.exe /codepage:65001 ^
//       /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll ^
//       SixM-Manager.cs
//
// 用法：和 sixm-server.exe 放同一个目录，双击。
// 首次运行自动 `sixm-server init`、补 control 配置、启动服务器，并给出房间链接。

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

// ─────────────────────────────── 设计令牌 ───────────────────────────────
// 取自 ui-ux-pro-max：cinematic dark + 靛蓝强调色、14 圆角、1px 半透明描边、
// 4/8/12/16/24 间距节奏（密度 8 = 紧凑看板）。
static class Theme
{
    public static readonly Color Bg = Color.FromArgb(8, 9, 13);
    public static readonly Color Side = Color.FromArgb(11, 13, 19);
    public static readonly Color Card = Color.FromArgb(17, 20, 28);
    public static readonly Color Card2 = Color.FromArgb(23, 27, 37);
    public static readonly Color Card3 = Color.FromArgb(31, 36, 49);
    public static readonly Color Line = Color.FromArgb(34, 39, 54);
    public static readonly Color Text = Color.FromArgb(236, 237, 240);
    public static readonly Color Muted = Color.FromArgb(138, 143, 156);
    public static readonly Color Faint = Color.FromArgb(94, 100, 116);
    public static readonly Color Accent = Color.FromArgb(110, 123, 255);
    public static readonly Color AccentHi = Color.FromArgb(139, 149, 255);
    public static readonly Color AccentSoft = Color.FromArgb(34, 40, 82);
    public static readonly Color Ok = Color.FromArgb(63, 207, 142);
    public static readonly Color Bad = Color.FromArgb(255, 107, 107);
    public static readonly Color Warn = Color.FromArgb(240, 180, 41);

    public static readonly Font Title = new Font("Microsoft YaHei UI", 11.5f, FontStyle.Bold);
    public static readonly Font Page = new Font("Microsoft YaHei UI", 15f, FontStyle.Bold);
    public static readonly Font H = new Font("Microsoft YaHei UI", 10f, FontStyle.Bold);
    public static readonly Font Body = new Font("Microsoft YaHei UI", 9f);
    public static readonly Font Small = new Font("Microsoft YaHei UI", 8.25f);
    public static readonly Font Mono = new Font("Consolas", 9f);
    public static readonly Font Num = new Font("Consolas", 20f, FontStyle.Bold);
}

static class Round
{
    public static GraphicsPath Path(Rectangle r, int rad)
    {
        var p = new GraphicsPath();
        int d = Math.Max(2, rad * 2);
        if (d > r.Width) d = r.Width;
        if (d > r.Height) d = r.Height;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}

// ─────────────────────────────── 基础控件 ───────────────────────────────
class Card : Panel
{
    public int Radius = 14;
    public Color Fill = Theme.Card;
    public bool Border = true;
    public Card()
    {
        DoubleBuffered = true;
        BackColor = Theme.Bg;
        SetStyle(ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.AllPaintingInWmPaint, true);
        SetStyle(ControlStyles.OptimizedDoubleBuffer, true);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Theme.Bg);
        var r = new Rectangle(0, 0, Width - 1, Height - 1);
        if (r.Width <= 2 || r.Height <= 2) return;
        using (var path = Round.Path(r, Radius))
        {
            using (var b = new SolidBrush(Fill)) g.FillPath(b, path);
            if (Border) using (var pen = new Pen(Theme.Line)) g.DrawPath(pen, path);
        }
        if (Fill != Theme.Bg)
            using (var pen = new Pen(Color.FromArgb(13, 255, 255, 255)))
                g.DrawLine(pen, Radius, 1, Width - Radius - 1, 1);
        base.OnPaint(e);
    }
}

class Nav : Panel
{
    public bool Selected;
    public int Kind;
    string caption;
    public Nav(string text, int kind)
    {
        caption = text; Kind = kind;
        Height = 44; Dock = DockStyle.Top;
        BackColor = Theme.Side; Cursor = Cursors.Hand;
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint, true);
        SetStyle(ControlStyles.OptimizedDoubleBuffer, true);
        MouseEnter += (s, e) => { if (!Selected) { BackColor = Theme.Card; Invalidate(); } };
        MouseLeave += (s, e) => { if (!Selected) { BackColor = Theme.Side; Invalidate(); } };
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Selected ? Theme.Card : BackColor);
        if (Selected)
            using (var b = new SolidBrush(Theme.Accent))
                g.FillRectangle(b, 0, 10, 3, Height - 20);
        var col = Selected ? Theme.Accent : Theme.Faint;
        using (var pen = new Pen(col, 1.4f))
            DrawIcon(g, pen, new Rectangle(22, Height / 2 - 7, 14, 14));
        TextRenderer.DrawText(g, caption, Selected ? Theme.H : Theme.Body,
            new Rectangle(48, 0, Width - 48, Height), Selected ? Theme.Text : Theme.Muted,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPadding);
        base.OnPaint(e);
    }
    void DrawIcon(Graphics g, Pen pen, Rectangle r)
    {
        switch (Kind)
        {
            case 0: // 概览：四宫格
                g.DrawRectangle(pen, r.X, r.Y, 5, 5);
                g.DrawRectangle(pen, r.X + 8, r.Y, 5, 5);
                g.DrawRectangle(pen, r.X, r.Y + 8, 5, 5);
                g.DrawRectangle(pen, r.X + 8, r.Y + 8, 5, 5);
                break;
            case 1: // 玩家：头 + 肩
                g.DrawEllipse(pen, r.X + 4, r.Y, 6, 6);
                g.DrawArc(pen, r.X, r.Y + 6, r.Width, 10, 200, 140);
                break;
            case 2: // 世界：球体 + 经线
                g.DrawEllipse(pen, r);
                g.DrawEllipse(pen, r.X + 4, r.Y, r.Width - 8, r.Height);
                g.DrawLine(pen, r.X, r.Y + r.Height / 2, r.Right - 1, r.Y + r.Height / 2);
                break;
            case 3: // 穿透：中心节点 + 三条出线
                g.DrawEllipse(pen, r.X + 4, r.Y, 6, 6);
                g.DrawLine(pen, r.X + 7, r.Y + 6, r.X + 2, r.Bottom - 3);
                g.DrawLine(pen, r.X + 7, r.Y + 6, r.X + 7, r.Bottom - 3);
                g.DrawLine(pen, r.X + 7, r.Y + 6, r.Right - 2, r.Bottom - 3);
                g.DrawRectangle(pen, r.X, r.Bottom - 4, 4, 4);
                g.DrawRectangle(pen, r.X + 5, r.Bottom - 4, 4, 4);
                g.DrawRectangle(pen, r.Right - 4, r.Bottom - 4, 4, 4);
                break;
            default: // 设置：环 + 齿
                g.DrawEllipse(pen, r.X + 3, r.Y + 3, r.Width - 6, r.Height - 6);
                g.DrawLine(pen, r.X + 7, r.Y, r.X + 7, r.Y + 2);
                g.DrawLine(pen, r.X + 7, r.Bottom - 2, r.X + 7, r.Bottom);
                g.DrawLine(pen, r.X, r.Y + 7, r.X + 2, r.Y + 7);
                g.DrawLine(pen, r.Right - 2, r.Y + 7, r.Right, r.Y + 7);
                break;
        }
    }
}

class Pill : Control
{
    public string Line1 = "未连接";
    public string Line2 = "";
    public Color Dot = Theme.Faint;
    public Pill()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
        Width = 236; Height = 32;
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var path = Round.Path(new Rectangle(0, 0, Width - 1, Height - 1), 16))
        using (var b = new SolidBrush(Theme.Card2))
        using (var pen = new Pen(Theme.Line))
        {
            g.FillPath(b, path);
            g.DrawPath(pen, path);
        }
        using (var b = new SolidBrush(Dot)) g.FillEllipse(b, 14, Height / 2 - 3, 6, 6);
        TextRenderer.DrawText(g, Line1, Theme.Small, new Rectangle(28, 0, Width - 96, Height), Theme.Text,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPadding);
        if (Line2.Length > 0)
            TextRenderer.DrawText(g, Line2, Theme.Small, new Rectangle(Width - 108, 0, 96, Height), Theme.Faint,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Right | TextFormatFlags.NoPadding);
    }
    public void Set(string l1, string l2, Color dot)
    {
        Line1 = l1; Line2 = l2; Dot = dot; Invalidate();
    }
}

class Stat : Control
{
    public string Cap = "";
    public string Value = "-";
    public string Sub = "";
    public Color AccentBar = Theme.Accent;
    public float Frac = -1f;
    public Font ValueFont = Theme.Num;
    public Stat()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = new Rectangle(0, 0, Width - 1, Height - 1);
        using (var path = Round.Path(r, 14))
        {
            using (var b = new SolidBrush(Theme.Card)) g.FillPath(b, path);
            using (var pen = new Pen(Theme.Line)) g.DrawPath(pen, path);
        }
        using (var pen = new Pen(Color.FromArgb(13, 255, 255, 255))) g.DrawLine(pen, 14, 1, Width - 15, 1);

        TextRenderer.DrawText(g, Cap, Theme.Small, new Rectangle(16, 11, Width - 32, 16), Theme.Muted,
            TextFormatFlags.Left | TextFormatFlags.NoPadding);
        TextRenderer.DrawText(g, Value, ValueFont, new Rectangle(14, 30, Width - 28, 34), Theme.Text,
            TextFormatFlags.Left | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
        if (Sub.Length > 0)
            TextRenderer.DrawText(g, Sub, Theme.Small, new Rectangle(16, Height - 26, Width - 32, 16), Theme.Faint,
                TextFormatFlags.Left | TextFormatFlags.NoPadding);

        if (Frac >= 0f)
        {
            var track = new Rectangle(16, Height - 10, Width - 32, 3);
            using (var b = new SolidBrush(Theme.Card3)) g.FillRectangle(b, track);
            int w = (int)(track.Width * Math.Max(0f, Math.Min(1f, Frac)));
            if (w > 0) using (var b = new SolidBrush(AccentBar)) g.FillRectangle(b, new Rectangle(track.X, track.Y, w, 3));
        }
    }
}

// 自绘日志：没有系统白滚动条，配色统一，滚轮往回翻。
class LogView : Control
{
    class Line { public string Stamp; public string Msg; public Color Color; }
    readonly List<Line> lines = new List<Line>();
    int scroll;          // 从底部往上滚的行数
    public LogView()
    {
        DoubleBuffered = true;
        BackColor = Theme.Side;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
    }
    public void Add(string stamp, string msg, Color color)
    {
        lines.Add(new Line { Stamp = stamp, Msg = msg, Color = color });
        if (lines.Count > 2000) lines.RemoveRange(0, 500);
        if (scroll > 0) scroll = Math.Min(scroll + 1, Math.Max(0, lines.Count - 1));
        Invalidate();
    }
    public void ClearAll() { lines.Clear(); scroll = 0; Invalidate(); }
    protected override void OnMouseWheel(MouseEventArgs e)
    {
        int lh = LineHeight();
        int visible = Math.Max(1, (Height - 8) / lh);
        scroll += e.Delta > 0 ? 3 : -3;
        scroll = Math.Max(0, Math.Min(scroll, Math.Max(0, lines.Count - visible)));
        Invalidate();
        base.OnMouseWheel(e);
    }
    int LineHeight() { return TextRenderer.MeasureText("Ag", Theme.Mono).Height + 2; }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Theme.Side);
        int lh = LineHeight();
        int visible = Math.Max(1, (Height - 8) / lh);
        int end = lines.Count - scroll;
        int start = Math.Max(0, end - visible);
        int y = 6;
        for (int i = start; i < end; i++)
        {
            var l = lines[i];
            int w = TextRenderer.MeasureText(l.Stamp + "  ", Theme.Mono).Width;
            TextRenderer.DrawText(g, l.Stamp, Theme.Mono, new Rectangle(0, y, w, lh), Theme.Faint,
                TextFormatFlags.Left | TextFormatFlags.NoPadding);
            TextRenderer.DrawText(g, l.Msg, Theme.Mono, new Rectangle(w, y, Width - w - 4, lh), l.Color,
                TextFormatFlags.Left | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
            y += lh;
        }
        base.OnPaint(e);
    }
}

// ─────────────────────────────── 控制通道客户端 ───────────────────────────────
static class Ctl
{
    public static Dictionary<string, object> Send(string host, int port, string token, string cmd, Dictionary<string, object> extra, int timeoutMs)
    {
        var req = new Dictionary<string, object>();
        req["id"] = (int)(DateTime.UtcNow.Ticks % 100000);
        req["cmd"] = cmd;
        if (token != null && token.Length > 0) req["token"] = token;
        if (extra != null) foreach (var kv in extra) req[kv.Key] = kv.Value;
        string line = new JavaScriptSerializer().Serialize(req) + "\n";
        using (var c = new TcpClient())
        {
            var ar = c.BeginConnect(host, port, null, null);
            if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) throw new Exception("控制端口无响应（服务器没跑起来？）");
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
                if (sb.ToString().IndexOf('\n') >= 0) break;
            }
            var text = sb.ToString().Trim();
            if (text.Length == 0) throw new Exception("控制端口没有回答");
            return new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(text);
        }
    }
    public static bool Ok(Dictionary<string, object> r) { object v; return r != null && r.TryGetValue("ok", out v) && v is bool && (bool)v; }
    public static string Error(Dictionary<string, object> r) { object v; return r != null && r.TryGetValue("error", out v) ? Convert.ToString(v) : "未知错误"; }
    public static object Result(Dictionary<string, object> r) { object v; return r != null && r.TryGetValue("result", out v) ? v : null; }
}

// ─────────────────────────── ChmlFrp 内网穿透 API ───────────────────────────
// 官方 API v2：https://cf-v2.uapis.cn
//   /tunnel?token=<面板Token>                       隧道列表
//   /tunnel_config?token=&node=&tunnel_names=a,b    frpc.ini 文本
//   /create_tunnel  (POST JSON)                     新建隧道
// 注：/login 现在要额外带 access_token（面板的验证门槛），所以管理器只认面板 Token。
static class Chml
{
    public const string Base = "https://cf-v2.uapis.cn";

    static string Read(HttpWebRequest req)
    {
        req.Timeout = 15000;
        req.ReadWriteTimeout = 15000;
        req.UserAgent = "SixM-Manager/4.0 (+GTA6 LarpCity)";
        req.Accept = "application/json";
        req.KeepAlive = false;
        try { req.Proxy = null; } catch { }
        try { ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12; } catch { }
        using (var resp = (HttpWebResponse)req.GetResponse())
        using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            return sr.ReadToEnd();
    }

    // 本机 .NET 4.8 和 cf-v2 的 TLS 握手会对不上（curl 正常），所以优先走系统自带 curl.exe
    static string Curl(string args)
    {
        var psi = new ProcessStartInfo("curl.exe", args);
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.StandardOutputEncoding = Encoding.UTF8;
        psi.StandardErrorEncoding = Encoding.UTF8;
        using (var p = Process.Start(psi))
        {
            var outp = p.StandardOutput.ReadToEnd();
            var err = p.StandardError.ReadToEnd();
            p.WaitForExit(8000);
            if (outp.Trim().Length == 0)
                throw new Exception("curl 无返回" + (err.Trim().Length > 0 ? "：" + err.Trim() : ""));
            return outp;
        }
    }

    static string Get(string path, params string[] kv)
    {
        var sb = new StringBuilder(Base).Append(path);
        for (int i = 0; i + 1 < kv.Length; i += 2)
            sb.Append(i == 0 ? "?" : "&").Append(Uri.EscapeDataString(kv[i])).Append("=")
              .Append(Uri.EscapeDataString(kv[i + 1] == null ? "" : kv[i + 1]));
        try { return Curl("-sS --max-time 20 \"" + sb + "\""); }
        catch { return Read((HttpWebRequest)WebRequest.Create(sb.ToString())); }
    }

    static string PostJson(string path, Dictionary<string, object> body)
    {
        var json = new JavaScriptSerializer().Serialize(body);
        var tmp = Path.Combine(Path.GetTempPath(), "sixm_chml_" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(tmp, json, new UTF8Encoding(false));
        try
        {
            return Curl("-sS --max-time 25 -H \"Content-Type: application/json\" --data-binary @\"" + tmp + "\" \"" + Base + path + "\"");
        }
        catch
        {
            var req = (HttpWebRequest)WebRequest.Create(Base + path);
            req.Method = "POST";
            req.ContentType = "application/json";
            var bytes = Encoding.UTF8.GetBytes(json);
            req.ContentLength = bytes.Length;
            using (var s = req.GetRequestStream()) s.Write(bytes, 0, bytes.Length);
            return Read(req);
        }
        finally { try { File.Delete(tmp); } catch { } }
    }

    public static Dictionary<string, object> Json(string s)
    {
        return new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(s);
    }

    public static string Str(Dictionary<string, object> d, string k)
    {
        object v;
        return d != null && d.TryGetValue(k, out v) && v != null ? Convert.ToString(v) : "";
    }

    static void Ensure(Dictionary<string, object> d)
    {
        if (Str(d, "state") != "success") throw new Exception(Str(d, "msg").Length > 0 ? Str(d, "msg") : "ChmlFrp 返回失败");
    }

    static List<Dictionary<string, object>> ListOf(Dictionary<string, object> d)
    {
        var list = new List<Dictionary<string, object>>();
        object data;
        if (d.TryGetValue("data", out data))
        {
            var arr = data as ArrayList;
            if (arr != null) foreach (var it in arr) { var m = it as Dictionary<string, object>; if (m != null) list.Add(m); }
        }
        return list;
    }

    // 带 SSO 登录态（Bearer JWT）的请求
    public static string GetAuth(string path, string jwt, params string[] kv)
    {
        var sb = new StringBuilder(Base).Append(path);
        for (int i = 0; i + 1 < kv.Length; i += 2)
            sb.Append(i == 0 ? "?" : "&").Append(Uri.EscapeDataString(kv[i])).Append("=")
              .Append(Uri.EscapeDataString(kv[i + 1] == null ? "" : kv[i + 1]));
        return Curl("-sS --max-time 20 -H \"Authorization: Bearer " + jwt + "\" \"" + sb + "\"");
    }

    // 用 refresh_token 换新的 access_token（OAuth2 一次性轮换：换完旧的立刻失效，必须存新的）
    public static Dictionary<string, object> Refresh(string rt)
    {
        var d = Json(PostJson("/sso/refresh", new Dictionary<string, object> { { "refresh_token", rt } }));
        object data;
        if (d != null && d.TryGetValue("data", out data))
        {
            var m = data as Dictionary<string, object>;
            if (m != null && Str(m, "access_token").Length > 0) return m;
        }
        throw new Exception(d == null ? "刷新接口无返回" : (Str(d, "message").Length > 0 ? Str(d, "message") : "刷新失败"));
    }

    public static List<Dictionary<string, object>> TunnelsJwt(string jwt)
    {
        var d = Json(GetAuth("/tunnel", jwt));
        Ensure(d);
        return ListOf(d);
    }

    public static Dictionary<string, object> UserInfoJwt(string jwt)
    {
        var d = Json(GetAuth("/userinfo", jwt));
        Ensure(d);
        object data;
        return d.TryGetValue("data", out data) ? data as Dictionary<string, object> : null;
    }

    public static string NodeIp(string jwt, string node)
    {
        try
        {
            var d = Json(GetAuth("/nodeinfo", jwt, "node", node));
            object data;
            var m = d.TryGetValue("data", out data) ? data as Dictionary<string, object> : null;
            if (m == null) return "";
            var ip = Str(m, "ip");
            if (ip.Trim().Length == 0) ip = Str(m, "host");
            return ip.Trim();
        }
        catch { return ""; }
    }

    public static List<Dictionary<string, object>> Tunnels(string token)
    {
        var d = Json(Get("/tunnel", "token", token));
        Ensure(d);
        return ListOf(d);
    }

    // 节点列表：/node 不需要 token 也能读（name/area/udp/nodegroup/state）
    // 注意这个接口返回的是 {code,msg,data}，没有 state 字段，不能走 Ensure
    public static List<Dictionary<string, object>> Nodes()
    {
        var d = Json(Get("/node"));
        var list = ListOf(d);
        if (list.Count == 0)
            throw new Exception(Str(d, "msg").Length > 0 ? Str(d, "msg") : "节点表为空");
        return list;
    }

    public static string ConfigText(string token, string node, string names)
    {
        var d = Json(Get("/tunnel_config", "token", token, "node", node, "tunnel_names", names));
        Ensure(d);
        var text = Str(d, "data");
        if (text.Trim().Length == 0) throw new Exception("ChmlFrp 返回了空配置");
        return text;
    }

    public static Dictionary<string, object> CreateTunnel(string token, string name, string node, int localPort, int remotePort)    {
        var body = new Dictionary<string, object>();
        body["token"] = token;
        body["tunnelname"] = name;
        body["node"] = node;
        body["localip"] = "127.0.0.1";
        body["porttype"] = "udp";
        body["localport"] = localPort;
        body["remoteport"] = remotePort;
        body["encryption"] = "false";
        body["compression"] = "false";
        var d = Json(PostJson("/create_tunnel", body));
        Ensure(d);
        return d;
    }

    // 隧道 → 连接地址：http/https 给的是域名，tcp/udp 给的是 节点域名:外网端口
    public static string Addr(Dictionary<string, object> t)
    {
        var dorp = Str(t, "dorp").Trim();
        var ip = Str(t, "ip").Trim();
        if (dorp.Length == 0) return "";
        if (dorp.IndexOf(':') >= 0) return dorp;
        if (dorp.IndexOf('.') >= 0) return dorp;                 // 绑定的域名
        if (ip.Length == 0) return "";
        return ip + ":" + dorp;
    }
}

class Toml
{
    public readonly List<string> Lines = new List<string>();
    public string Path;
    public static Toml Load(string path)
    {
        var t = new Toml(); t.Path = path;
        if (File.Exists(path)) t.Lines.AddRange(File.ReadAllLines(path));
        return t;
    }
    public string Get(string key)
    {
        var re = new Regex(@"^\s*" + Regex.Escape(key) + @"\s*=\s*(.*)$");
        foreach (var l in Lines)
        {
            var m = re.Match(l);
            if (m.Success)
            {
                var v = m.Groups[1].Value.Trim();
                int hash = v.IndexOf('#');
                if (hash > 0) v = v.Substring(0, hash).Trim();
                return v.Trim('"');
            }
        }
        return null;
    }
    public bool Has(string key)
    {
        var re = new Regex(@"^\s*" + Regex.Escape(key) + @"\s*=");
        foreach (var l in Lines) if (re.IsMatch(l)) return true;
        return false;
    }
    public void FixKey(string key, string value, string comment)
    {
        var re = new Regex(@"^\s*" + Regex.Escape(key) + @"\s*=");
        string line = key + " = \"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        int sectionAt = -1;
        for (int i = 0; i < Lines.Count; i++) if (Lines[i].TrimStart().StartsWith("[")) { sectionAt = i; break; }
        int keyAt = -1;
        for (int i = 0; i < Lines.Count; i++) if (re.IsMatch(Lines[i])) { keyAt = i; break; }
        if (keyAt >= 0 && (sectionAt < 0 || keyAt < sectionAt)) { Lines[keyAt] = line; return; }
        if (keyAt >= 0) { Lines.RemoveAt(keyAt); if (sectionAt > keyAt) sectionAt--; }
        int at = sectionAt >= 0 ? sectionAt : Lines.Count;
        if (comment != null) { Lines.Insert(at, "# " + comment); at++; }
        Lines.Insert(at, line);
    }
    public void FixNumber(string key, int value)
    {
        var re = new Regex(@"^\s*" + Regex.Escape(key) + @"\s*=");
        int sectionAt = -1;
        for (int i = 0; i < Lines.Count; i++) if (Lines[i].TrimStart().StartsWith("[")) { sectionAt = i; break; }
        int keyAt = -1;
        for (int i = 0; i < Lines.Count; i++) if (re.IsMatch(Lines[i])) { keyAt = i; break; }
        if (keyAt >= 0 && (sectionAt < 0 || keyAt < sectionAt)) { Lines[keyAt] = key + " = " + value; return; }
        if (keyAt >= 0) { Lines.RemoveAt(keyAt); if (sectionAt > keyAt) sectionAt--; }
        Lines.Insert(sectionAt >= 0 ? sectionAt : Lines.Count, key + " = " + value);
    }
    public void Save() { File.WriteAllText(Path, string.Join("\r\n", Lines.ToArray()) + "\r\n"); }
}

// ─────────────────────────────── 节点测速 ───────────────────────────────
// 设计：无边框深色弹窗；顶部推荐卡（最快节点 + 一眼可用的主按钮）；
// 中部自绘列表（延迟色阶胶囊 + 对齐列 + 细滚动条）；底部进度与次/主按钮分层。
class NodePick : Form
{
    public class Row
    {
        public string Name = "";
        public string Host = "";      // 可测速的地址（节点 IP / 域名）
        public string Area = "";
        public string Group = "";
        public int Ms = -1;
        public int Jitter = -1;
        public string Tag = "节点";
    }

    const int ItemH = 40;
    const int PadL = 12;

    readonly List<Row> rows;
    readonly Panel head, best, view;
    readonly Label bestCap, bestName, bestSub, footHint;
    readonly Button test, use, close, useBest;
    readonly Progress progress;

    volatile bool busy;
    volatile bool pending;
    volatile int done, total;
    int sel = -1, hover = -1, top = 0;
    Point dragFrom, dragStart;
    bool dragging;

    public Row Chosen;

    public NodePick(List<Row> items)
    {
        rows = items;

        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        ClientSize = new Size(840, 580);
        BackColor = Theme.Bg;
        ForeColor = Theme.Text;
        Font = Theme.Body;
        DoubleBuffered = true;
        KeyPreview = true;

        // 顶部标题条
        head = new Panel { Left = 0, Top = 0, Width = ClientSize.Width, Height = 58, BackColor = Theme.Bg };
        head.Paint += (s, e) =>
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var b = new SolidBrush(Theme.Accent)) g.FillEllipse(b, 20, 21, 8, 8);
        };
        var cap = new Label
        {
            Text = "节点测速", Left = 38, Top = 12, AutoSize = true,
            ForeColor = Theme.Text, Font = Theme.H, BackColor = Theme.Bg
        };
        var sub = new Label
        {
            Text = "ICMP · 每个节点 4 次取平均 · 数字越小越好", Left = 40, Top = 33, AutoSize = true,
            ForeColor = Theme.Faint, Font = Theme.Small, BackColor = Theme.Bg
        };
        close = new Button { Text = "✕", Left = ClientSize.Width - 46, Top = 14, Width = 30, Height = 30 };
        close.FlatStyle = FlatStyle.Flat;
        close.FlatAppearance.BorderSize = 0;
        close.BackColor = Theme.Bg;
        close.ForeColor = Theme.Muted;
        close.Font = new Font("Segoe UI", 10f);
        close.Cursor = Cursors.Hand;
        close.Click += (s, e) => Close();
        head.Controls.AddRange(new Control[] { cap, sub, close });

        // 推荐卡
        best = new Panel { Left = 18, Top = 66, Width = ClientSize.Width - 36, Height = 96, BackColor = Theme.Card };
        best.Paint += (s, e) => PaintCard(e.Graphics, best.ClientRectangle, Theme.Accent);
        bestCap = new Label
        {
            Text = "推荐节点", Left = 20, Top = 14, AutoSize = true,
            ForeColor = Theme.Muted, Font = Theme.Small, BackColor = Theme.Card
        };
        bestName = new Label
        {
            Text = "测速中…", Left = 20, Top = 36, AutoSize = true,
            ForeColor = Theme.Text, Font = new Font("Microsoft YaHei UI", 15f, FontStyle.Bold), BackColor = Theme.Card
        };
        bestSub = new Label
        {
            Text = "结果出来后这里自动选最快的一个", Left = 21, Top = 70, AutoSize = true,
            ForeColor = Theme.Faint, Font = Theme.Small, BackColor = Theme.Card
        };
        useBest = new Button { Text = "使用最快节点", Left = best.Width - 160, Top = 29, Width = 142, Height = 40 };
        useBest.FlatStyle = FlatStyle.Flat;
        useBest.FlatAppearance.BorderSize = 0;
        useBest.BackColor = Theme.Accent;
        useBest.ForeColor = Color.White;
        useBest.Font = Theme.H;
        useBest.Cursor = Cursors.Hand;
        useBest.Enabled = false;
        useBest.Click += (s, e) => TakeBest();
        best.Controls.AddRange(new Control[] { bestCap, bestName, bestSub, useBest });

        // 列头
        var colHead = new Panel { Left = 18, Top = 174, Width = ClientSize.Width - 36, Height = 22, BackColor = Theme.Bg };
        colHead.Paint += (s, e) =>
        {
            var g = e.Graphics;
            TextRenderer.DrawText(g, "延迟", Theme.Small, new Rectangle(PadL, 2, 90, 16), Theme.Faint, TextFormatFlags.Left);
            TextRenderer.DrawText(g, "节点", Theme.Small, new Rectangle(104, 2, 240, 16), Theme.Faint, TextFormatFlags.Left);
            TextRenderer.DrawText(g, "地区 / 权限组", Theme.Small, new Rectangle(348, 2, 300, 16), Theme.Faint, TextFormatFlags.Left);
            TextRenderer.DrawText(g, "协议", Theme.Small, new Rectangle(colHead.Width - 92, 2, 60, 16), Theme.Faint, TextFormatFlags.Right);
        };

        // 自绘列表（不用 ListBox：系统滚动条会破坏深色观感）
        view = new Panel
        {
            Left = 18, Top = 198, Width = ClientSize.Width - 36, Height = ClientSize.Height - 198 - 92,
            BackColor = Theme.Card
        };
        view.Paint += (s, e) => PaintRows(e.Graphics);
        view.MouseDown += ViewDown;
        view.MouseMove += (s, e) => { int i = RowAt(e.Y); if (i != hover) { hover = i; view.Invalidate(); } };
        view.MouseLeave += (s, e) => { hover = -1; view.Invalidate(); };
        view.MouseDoubleClick += (s, e) => { if (RowAt(e.Y) >= 0) Take(); };
        view.MouseWheel += (s, e) => { ScrollTo(top - e.Delta / 120 * (ItemH * 2)); };

        // 底部
        progress = new Progress { Left = 18, Top = ClientSize.Height - 70, Width = 300, Height = 4, BackColor = Theme.Bg };
        footHint = new Label
        {
            Text = "共 " + rows.Count + " 个节点", Left = 18, Top = ClientSize.Height - 60, AutoSize = true,
            ForeColor = Theme.Faint, Font = Theme.Small, BackColor = Theme.Bg
        };
        test = Ghost("重新测速", ClientSize.Width - 366, ClientSize.Height - 74, 110, 40);
        test.Click += (s, e) => { if (busy) { pending = true; footHint.Text = "测完后会自动再跑一轮…"; } else RunTest(); };
        use = Ghost("使用选中", ClientSize.Width - 248, ClientSize.Height - 74, 110, 40);
        use.Click += (s, e) => Take();
        var cancel = Ghost("关闭", ClientSize.Width - 130, ClientSize.Height - 74, 112, 40);
        cancel.Click += (s, e) => Close();

        Controls.AddRange(new Control[] { head, best, colHead, view, progress, footHint, test, use, cancel });

        // 拖动
        MouseEventHandler down = (s, e) => { dragging = true; dragFrom = e.Location; };
        MouseEventHandler move = (s, e) =>
        {
            if (!dragging) return;
            Left += e.X - dragFrom.X;
            Top += e.Y - dragFrom.Y;
        };
        MouseEventHandler up = (s, e) => dragging = false;
        head.MouseDown += down; head.MouseMove += move; head.MouseUp += up;
        head.MouseDown += (s, e) => { dragStart = e.Location; };

        KeyDown += (s, e) =>
        {
            if (e.KeyCode == Keys.Escape) Close();
            else if (e.KeyCode == Keys.Enter) Take();
            else if (e.KeyCode == Keys.Down) { sel = Math.Min(rows.Count - 1, sel + 1); EnsureVisible(sel); view.Invalidate(); }
            else if (e.KeyCode == Keys.Up) { sel = Math.Max(0, sel - 1); EnsureVisible(sel); view.Invalidate(); }
        };

        Paint += (s, e) =>
        {
            using (var pen = new Pen(Theme.Line)) e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        };

        var shotPath = Environment.GetEnvironmentVariable("SIXM_NODESHOT");
        if (!string.IsNullOrEmpty(shotPath))
            Shown += (s, e) =>
            {
                var tm = new System.Windows.Forms.Timer { Interval = 30000 };
                tm.Tick += (a, b) =>
                {
                    tm.Stop();
                    try
                    {
                        using (var bmp = new Bitmap(ClientSize.Width, ClientSize.Height))
                        {
                            DrawToBitmap(bmp, new Rectangle(0, 0, ClientSize.Width, ClientSize.Height));
                            bmp.Save(shotPath, System.Drawing.Imaging.ImageFormat.Png);
                        }
                    }
                    catch { }
                    Close();
                };
                tm.Start();
            };
    }

    Button Ghost(string text, int x, int y, int w, int h)
    {
        var b = new Button { Text = text, Left = x, Top = y, Width = w, Height = h };
        b.FlatStyle = FlatStyle.Flat;
        b.BackColor = Theme.Card2;
        b.ForeColor = Theme.Text;
        b.Font = Theme.Body;
        b.Cursor = Cursors.Hand;
        b.FlatAppearance.BorderSize = 1;
        b.FlatAppearance.BorderColor = Theme.Line;
        return b;
    }

    static void PaintCard(Graphics g, Rectangle r, Color accent)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var rr = new Rectangle(r.X, r.Y, r.Width - 1, r.Height - 1);
        using (var path = Round.Path(rr, 14))
        {
            using (var b = new SolidBrush(Theme.Card)) g.FillPath(b, path);
            using (var pen = new Pen(Theme.Line)) g.DrawPath(pen, path);
        }
        using (var b = new SolidBrush(accent)) g.FillRectangle(b, 1, 18, 3, r.Height - 36);
    }

    static Color MsColor(int ms)
    {
        if (ms < 0) return Theme.Faint;
        if (ms <= 60) return Theme.Ok;
        if (ms <= 150) return Theme.Warn;
        return Theme.Bad;
    }

    // ── 列表绘制 ──
    int ContentH { get { return rows.Count * ItemH; } }
    int MaxTop { get { return Math.Max(0, ContentH - view.Height); } }

    int RowAt(int y)
    {
        int i = (y + top) / ItemH;
        return i >= 0 && i < rows.Count ? i : -1;
    }

    void ScrollTo(int v)
    {
        top = Math.Max(0, Math.Min(MaxTop, v));
        view.Invalidate();
        Graphics.FromHwnd(view.Handle).Clear(Theme.Card);
    }

    void EnsureVisible(int i)
    {
        if (i < 0) return;
        int y = i * ItemH;
        if (y < top) ScrollTo(y);
        else if (y + ItemH > top + view.Height) ScrollTo(y + ItemH - view.Height);
    }

    void ViewDown(object sender, MouseEventArgs e)
    {
        int i = RowAt(e.Y);
        if (i >= 0) { sel = i; view.Invalidate(); }
    }

    void PaintRows(Graphics g)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var b = new SolidBrush(Theme.Card)) g.FillRectangle(b, 0, 0, view.Width, view.Height);

        int first = top / ItemH;
        int last = Math.Min(rows.Count - 1, (top + view.Height) / ItemH);
        for (int i = first; i <= last; i++)
        {
            var r = rows[i];
            int y = i * ItemH - top;
            var band = new Rectangle(0, y, view.Width, ItemH);
            bool isSel = i == sel;
            if (isSel) using (var b = new SolidBrush(Theme.Card3)) g.FillRectangle(b, band);
            else if (i == hover) using (var b = new SolidBrush(Color.FromArgb(255, 24, 28, 39))) g.FillRectangle(b, band);
            if (isSel) using (var b = new SolidBrush(Theme.Accent)) g.FillRectangle(b, 0, y, 3, ItemH);
            using (var pen = new Pen(Color.FromArgb(16, 255, 255, 255)))
                g.DrawLine(pen, 12, y + ItemH - 1, view.Width - 20, y + ItemH - 1);

            int mid = y + ItemH / 2;
            var col = MsColor(r.Ms);

            // 延迟胶囊
            var badge = new Rectangle(PadL, mid - 11, 78, 22);
            using (var path = Round.Path(badge, 7))
            {
                using (var b = new SolidBrush(Color.FromArgb(isSel ? 54 : 32, col))) g.FillPath(b, path);
                using (var pen = new Pen(Color.FromArgb(isSel ? 140 : 84, col))) g.DrawPath(pen, path);
            }
            var txt = r.Ms < 0 ? "—" : r.Ms + " ms";
            TextRenderer.DrawText(g, txt, Theme.Mono, badge, col, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

            // 名称
            TextRenderer.DrawText(g, r.Name, isSel ? Theme.H : Theme.Body, new Rectangle(104, mid - 10, 236, 22), Theme.Text,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);

            // 地区 / 权限组
            var meta = r.Area;
            if (r.Group.Length > 0) meta = meta.Length > 0 ? meta + " · " + r.Group : r.Group;
            if (r.Host.Length == 0) meta = meta.Length > 0 ? meta + " · 无地址" : "无地址";
            TextRenderer.DrawText(g, meta, Theme.Small, new Rectangle(348, mid - 10, 320, 22), Theme.Muted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);

            // 协议
            var tagCol = r.Tag == "UDP" ? Theme.AccentHi : Theme.Faint;
            TextRenderer.DrawText(g, r.Tag, Theme.Mono, new Rectangle(view.Width - 100, mid - 10, 74, 22), tagCol,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }

        // 细滚动条
        if (MaxTop > 0)
        {
            int trackX = view.Width - 9;
            int trackH = view.Height - 8;
            int thumbH = Math.Max(28, (int)((double)view.Height * view.Height / ContentH));
            int thumbY = 4 + (int)((double)top / MaxTop * (trackH - thumbH));
            using (var path = Round.Path(new Rectangle(trackX, 4, 6, trackH), 3))
            using (var b = new SolidBrush(Color.FromArgb(255, 26, 31, 43))) g.FillPath(b, path);
            using (var path = Round.Path(new Rectangle(trackX, thumbY, 6, thumbH), 3))
            using (var b = new SolidBrush(Color.FromArgb(255, 74, 84, 110))) g.FillPath(b, path);
        }
    }

    // ── 状态 ──
    void UpdateBest()
    {
        Row b = null;
        foreach (var r in rows) if (r.Ms >= 0 && (b == null || r.Ms < b.Ms)) b = r;
        if (b == null)
        {
            bestName.Text = "没测到可用节点";
            bestSub.Text = "检查网络，或在面板确认节点在线";
            useBest.Enabled = false;
            useBest.Tag = null;
            return;
        }
        bestName.Text = b.Name;
        var meta = b.Area;
        if (b.Group.Length > 0) meta = meta.Length > 0 ? meta + " · " + b.Group : b.Group;
        bestSub.Text = (b.Ms + "ms") + "　" + (meta.Length > 0 ? meta + "　" : "") +
            "抖动 ±" + (b.Jitter < 0 ? 0 : b.Jitter) + "ms";
        useBest.Enabled = true;
        useBest.Tag = b;
    }

    void TakeBest()
    {
        if (useBest.Tag is Row) { Chosen = (Row)useBest.Tag; DialogResult = DialogResult.OK; Close(); }
    }

    public void AddRows(List<Row> more)
    {
        if (IsDisposed || Disposing) return;
        if (more == null || more.Count == 0) { footHint.Text = "节点表是空的（/node 没返回数据）"; return; }
        rows.AddRange(more);
        total = rows.Count;
        view.Invalidate();
        footHint.Text = "共 " + rows.Count + " 个节点";
        if (!busy) UpdateBest();
    }

    public void AutoTest()
    {
        if (busy) { pending = true; return; }
        RunTest();
    }

    void Take()
    {
        if (sel < 0 || sel >= rows.Count) { footHint.Text = "先在列表里选一个节点（或点右上「使用最快节点」）"; return; }
        Chosen = rows[sel];
        DialogResult = DialogResult.OK;
        Close();
    }

    void RunTest()
    {
        if (busy) return;
        busy = true;
        pending = false;
        done = 0;
        total = rows.Count;
        test.Enabled = false;
        progress.Value = 0;
        footHint.Text = "正在测速 0 / " + total + "（没有地址的节点跳过）";

        var snapshot = rows.ToArray();
        var th = new Thread(() =>
        {
            foreach (var r in snapshot)
            {
                if (r.Host.Length == 0) { r.Ms = -1; r.Jitter = -1; }
                else
                {
                    var t = PingHost(r.Host);
                    r.Ms = t[0];
                    r.Jitter = t[1];
                }
                try
                {
                    BeginInvoke((Action)(() =>
                    {
                        if (IsDisposed) return;
                        done++;
                        progress.Value = total == 0 ? 100 : done * 100 / total;
                        footHint.Text = "正在测速 " + done + " / " + total;
                    }));
                }
                catch { }
            }
            try
            {
                if (IsDisposed || Disposing) { busy = false; return; }
                BeginInvoke((Action)(() =>
                {
                    if (IsDisposed || Disposing) { busy = false; return; }
                    try
                    {
                        rows.Sort((a, b) =>
                        {
                            if (a.Ms < 0 && b.Ms < 0) return string.Compare(a.Name, b.Name);
                            if (a.Ms < 0) return 1;
                            if (b.Ms < 0) return -1;
                            return a.Ms.CompareTo(b.Ms);
                        });
                        top = 0;
                        sel = rows.Count > 0 ? 0 : -1;
                        view.Invalidate();
                        UpdateBest();
                        int ok = 0;
                        foreach (var r in rows) if (r.Ms >= 0) ok++;
                        footHint.Text = "共 " + rows.Count + " 个节点，可测 " + ok + " 个 · 已按延迟排序";
                    }
                    catch { }
                    test.Enabled = true;
                    busy = false;
                    if (pending) RunTest();
                }));
            }
            catch { busy = false; }
        });
        th.IsBackground = true;
        th.Start();
    }

    // 返回 [平均ms, 抖动ms]；全失败返回 [-1,-1]
    static int[] PingHost(string host)
    {
        var times = new List<int>();
        try
        {
            using (var p = new System.Net.NetworkInformation.Ping())
            {
                for (int i = 0; i < 4; i++)
                {
                    try
                    {
                        var rep = p.Send(host, 1200);
                        if (rep != null && rep.Status == System.Net.NetworkInformation.IPStatus.Success)
                            times.Add((int)rep.RoundtripTime);
                    }
                    catch { }
                }
            }
        }
        catch { }
        if (times.Count == 0) return new int[] { -1, -1 };
        int sum = 0, min = int.MaxValue, max = 0;
        foreach (var t in times) { sum += t; if (t < min) min = t; if (t > max) max = t; }
        return new int[] { sum / times.Count, max - min };
    }
}


// 细进度条：不用系统 ProgressBar 的浅色槽
class Progress : Control
{
    int val;
    public int Value
    {
        get { return val; }
        set { val = Math.Max(0, Math.Min(100, value)); Invalidate(); }
    }
    public Progress() { DoubleBuffered = true; }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias;
        var track = new Rectangle(0, 1, Width, 3);
        using (var b = new SolidBrush(Theme.Card3)) g.FillRectangle(b, track);
        int w = (int)(Width * (val / 100.0));
        if (w > 0) using (var b = new SolidBrush(Theme.Accent)) g.FillRectangle(b, new Rectangle(0, 1, w, 3));
    }
}

public class Manager : Form
{
    // ── 运行时状态 ──
    string dir;
    string exeName = "sixm-server.exe";
    string Token = "";
    string ControlHost = "127.0.0.1";
    int ControlPort = 30121;
    Process proc;
    bool autoStart = true;
    bool attached;
    bool polling;
    bool loadingPlayers, loadingBans;   // 后台拉取中，防止连点排队
    bool closing;                       // 关窗中：后台线程不要再动 UI
    string roomName = "SixM 房间";
    string publicAddr = "";
    string chmlToken = "";
    string chmlJwt = "";
    string chmlRefresh = "";
    string chmlUser = "";
    string chmlLoginAt = "";   // 上次成功同步登录票的时间（写进 manager.json，重启后照样记得）
    string chmlNode = "";
    List<Dictionary<string, object>> tunnels = new List<Dictionary<string, object>>();
    Process frpc;
    DateTime frpcSkip = DateTime.MinValue;

    // ── 控件 ──
    Pill pill;
    Label pageTitle, pageSub, homeFp, homeVer;
    Panel pagesHost, pageHome, pagePlayers, pageWorld, pageTunnel, pageSetup, playerList, logPanel;
    Stat stPlayers, stCap, stLock, stPub;
    Label lanVal, pubVal, linkVal;
    Label playerCount, playerEmpty, banEmpty;
    Label logToggle;
    Panel playerHead;
    TextBox bindBox, passwordBox, controlBox, timeBox, weatherBox, sayBox, publicBox, roomBox;
    NumericUpDown maxBox;
    CheckBox ambientBox, autoBox;
    LogView log;
    Button startBtn;
    System.Windows.Forms.Timer poll;
    System.Windows.Forms.Timer probe;      // 隧道延迟/在线状态探测
    string usedTunnel = "";                // 当前在用的隧道名（判断"运行中"）
    List<Nav> navs = new List<Nav>();
    ListBox banList, tunnelList;
    Card bansCard, actionCard, roomCard, chmlAccCard, chmlTunCard, chmlPasteCard;
    Label chmlState, chmlAddr, pasteHint, chmlRoomHint, chmlTunCap, chmlTokenCap, chmlAccDivider, tip, tunTip, pasteCap, invCap, invPreview;
    Button chmlCopyInvite, chmlOpenRoom, chmlStopSrv, readLogin, signIn, openPanelAcc, bindBtn, unbindBtn, readLauncherBtn, followBtn, installFrpcBtn;
    Card chmlRoomCard, chmlInvCard;
    Panel invWrap;
    Panel tunMetrics;
    Label mMsCap, mMs, mStateCap, mState, mRunCap, mRun;
    TextBox chmlTokenBox, chmlNodeBox, chmlPortBox, chmlNameBox, pasteBox;
    Button pasteBtn, tRefresh, tCreate, tUse, tStart, tStop, tCopy, tNodes;
    Label tNodeL, tPortL, tNameL;

    // 整窗一次性合成：避免启动时卡片一块块画出来、拖动时闪
    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x02000000;   // WS_EX_COMPOSITED
            return cp;
        }
    }

    static IEnumerable<Control> AllChildren(Control c)
    {
        foreach (Control ch in c.Controls)
        {
            yield return ch;
            foreach (var d in AllChildren(ch)) yield return d;
        }
    }

    static void EnableDoubleBuffer(Control root)
    {
        var pi = typeof(Control).GetProperty("DoubleBuffered",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        if (pi == null) return;
        foreach (var c in AllChildren(root))
        {
            try { pi.SetValue(c, true, null); } catch { }
        }
    }

    public Manager()
    {        dir = AppDomain.CurrentDomain.BaseDirectory;
        ReadManagerJson();

        Text = "SixM 控制台";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(1140, 800);
        MinimumSize = new Size(1040, 720);
        DoubleBuffered = true;
        BackColor = Theme.Bg;
        Font = Theme.Body;
        KeyPreview = true;

        SuspendLayout();   // 先把整个窗口建完再一次性布局，避免一块块蹦出来

        BuildContent();     // 先加：Fill 最后参与停靠
        BuildLog();
        BuildSidebar();
        BuildTitleBar();
        Controls.SetChildIndex(pagesHost, 0);
        LoadSettings();
        EnableDoubleBuffer(this);
        ResumeLayout(false);
        PerformLayout();
        Refresh();
        poll = new System.Windows.Forms.Timer();
        poll.Interval = 2000;
        poll.Tick += (s, e) => Poll();
        poll.Start();

        KeyDown += (s, e) =>
        {
            if (e.KeyCode == Keys.F5) { Poll(); if (pagePlayers.Visible) LoadPlayers(); }
            if (e.KeyCode == Keys.Escape) CollapseLog(true);
        };

        Shown += (s, e) =>
        {
            // 首次运行要跑 sixm-server init（最多几秒），放后台，别让窗口一出来就假死
            Bg(() =>
            {
                EnsureConfig();
                Ui(() =>
                {
                    LoadSettings();
                    RefreshRoom();
                    if (autoStart) StartServer(); else SetStatus(false);
                });
            }, null);
            if (chmlToken.Length > 0) chmlTokenBox.Text = chmlToken;
            // 先列本机启动器的隧道（离线也能看到），有登录票再以面板为准——面板才拿得到域名
            try { ReadLauncher(); } catch { }
            SeedLoginUi();   // 窗口一出来就显示"记住的是哪个账号"，不等网络
            if (chmlRefresh.Length > 0 || chmlJwt.Length > 0) Bg(() => AutoRenew(), null);
            else if (chmlToken.Length > 0) LoadChml();
            var pg = Environment.GetEnvironmentVariable("SIXM_PAGE");
            if (!string.IsNullOrEmpty(pg)) { try { ShowPage(Convert.ToInt32(pg)); } catch { } }
            if (Environment.GetEnvironmentVariable("SIXM_NODES") == "1")
                BeginInvoke((Action)(() =>
                {
                    try { OpenNodes(); }
                    catch (Exception ex) { try { File.AppendAllText(Path.Combine(dir, "nodes_error.txt"), ex.ToString()); } catch { } }
                }));
            if (Environment.GetEnvironmentVariable("SIXM_LOGIN") == "1")
                BeginInvoke((Action)(() => { try { ReadLogin(); } catch { } }));
            // 调试钩子：假隧道（HTTP + UDP），验证「只留 UDP」与自动选用不会再越界
            if (Environment.GetEnvironmentVariable("SIXM_FAKE_TUNNELS") == "1")
            {
                var fakeTimer = new System.Windows.Forms.Timer { Interval = 3000 };
                fakeTimer.Tick += (s2, e2) =>
                {
                    fakeTimer.Stop();
                    var fake = new List<Dictionary<string, object>>();
                    fake.Add(new Dictionary<string, object> {
                        { "type", "http" }, { "name", "web" }, { "node", "中国香港-2" },
                        { "nport", "9000" }, { "dorp", "gvsdfd.owo.lat" }, { "ip", "23.147.68.176" }, { "state", "online" } });
                    fake.Add(new Dictionary<string, object> {
                        { "type", "udp" }, { "name", "room" }, { "node", "北京多线-2" },
                        { "nport", "9809" }, { "dorp", "35917" }, { "ip", "82.157.204.254" }, { "state", "online" } });
                    FillTunnels(fake);
                    AutoUseBest(fake);
                };
                fakeTimer.Start();
            }
        };

        FormClosing += (s, e) =>
        {
            // 关窗优先：先停轮询、标记收尾，后台线程不再碰 UI；写配置很快，不阻塞
            closing = true;
            try { if (poll != null) poll.Stop(); } catch { }
            try { WriteManagerJson(); } catch { }
        };
    }

    // ─────────────────────────── 顶栏 ───────────────────────────
    void BuildTitleBar()
    {
        var bar = new Panel { Dock = DockStyle.Top, Height = 54, BackColor = Theme.Side };
        var brand = new Panel { Left = 24, Top = 17, Width = 18, Height = 18, BackColor = Theme.Side };
        brand.Paint += (s, e) =>
        {
            var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = Round.Path(new Rectangle(0, 0, 17, 17), 5))
            using (var b = new SolidBrush(Theme.Accent)) g.FillPath(b, path);
            using (var f = new Font("Consolas", 9.5f, FontStyle.Bold))
                TextRenderer.DrawText(g, "6", f, new Rectangle(0, 0, 18, 18), Color.White,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        };
        var title = new Label { Text = "SixM 控制台", Left = 50, Top = 15, AutoSize = true, ForeColor = Theme.Text, Font = Theme.Title, BackColor = Color.Transparent };
        var chip = new Label { Text = "p11.155-cn", Left = 168, Top = 20, AutoSize = true, ForeColor = Theme.Muted, Font = Theme.Small, BackColor = Color.Transparent };
        var sub = new Label { Text = "GTA6 LarpCity · 自建联机", Left = 262, Top = 20, AutoSize = true, ForeColor = Theme.Faint, Font = Theme.Small, BackColor = Color.Transparent };

        pill = new Pill { Anchor = AnchorStyles.Top | AnchorStyles.Right };

        var min = WinBtn("—", 11f);
        var max = WinBtn("▢", 9f);
        var close = WinBtn("✕", 9.5f);
        close.MouseEnter += (s, e) => { close.BackColor = Theme.Bad; close.ForeColor = Color.White; };
        close.MouseLeave += (s, e) => { close.BackColor = Color.Transparent; close.ForeColor = Theme.Muted; };
        min.Click += (s, e) => WindowState = FormWindowState.Minimized;
        max.Click += (s, e) => WindowState = WindowState == FormWindowState.Maximized ? FormWindowState.Normal : FormWindowState.Maximized;
        close.Click += (s, e) => Close();

        bar.Controls.AddRange(new Control[] { brand, title, chip, sub, pill, close, max, min });
        bar.Resize += (s, e) =>
        {
            close.Left = bar.Width - 46; max.Left = bar.Width - 92; min.Left = bar.Width - 138;
            pill.Left = bar.Width - 138 - 16 - pill.Width;
        };
        bar.MouseDown += Drag;
        title.MouseDown += Drag;
        chip.MouseDown += Drag;
        sub.MouseDown += Drag;
        bar.DoubleClick += (s, e) => WindowState = WindowState == FormWindowState.Maximized ? FormWindowState.Normal : FormWindowState.Maximized;
        Controls.Add(bar);
    }

    Label WinBtn(string text, float size)
    {
        var b = new Label
        {
            Text = text, Width = 46, Height = 54, Top = 0,
            TextAlign = ContentAlignment.MiddleCenter, ForeColor = Theme.Muted,
            Font = new Font("Segoe UI", size), BackColor = Color.Transparent, Cursor = Cursors.Hand
        };
        b.MouseEnter += (s, e) => { if (b.BackColor == Color.Transparent) { b.BackColor = Theme.Card2; b.ForeColor = Theme.Text; } };
        b.MouseLeave += (s, e) => { if (b.BackColor == Theme.Card2) { b.BackColor = Color.Transparent; b.ForeColor = Theme.Muted; } };
        return b;
    }

    void Drag(object s, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        var c = (Control)s;
        c.Capture = false;
        Native.ReleaseCapture();
        Native.SendMessage(Handle, 0xA1, (IntPtr)0x2, IntPtr.Zero);
    }

    // ─────────────────────────── 侧栏 ───────────────────────────
    void BuildSidebar()
    {
        var side = new Panel { Dock = DockStyle.Left, Width = 196, BackColor = Theme.Side };
        side.Controls.Add(new Panel { Dock = DockStyle.Top, Height = 14, BackColor = Theme.Side });

        string[] names = { "概览", "玩家", "世界", "穿透", "设置" };
        for (int i = names.Length - 1; i >= 0; i--)
        {
            var n = new Nav(names[i], i);
            n.Tag = i;
            n.Click += (s, e) => ShowPage((int)((Control)s).Tag);
            navs.Add(n);
            side.Controls.Add(n);
        }

        var foot = new Panel { Dock = DockStyle.Bottom, Height = 64, BackColor = Theme.Side };
        var v = new Label { Text = "v7 · p11.155-cn", Left = 24, Top = 28, AutoSize = true, ForeColor = Theme.Faint, Font = Theme.Small, BackColor = Theme.Side };
        foot.Controls.Add(v);
        side.Controls.Add(foot);
        Controls.Add(side);
    }

    // ─────────────────────────── 内容框架 ───────────────────────────
    void BuildContent()
    {
        pagesHost = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg, Padding = new Padding(26, 0, 26, 12) };

        var head = new Panel { Dock = DockStyle.Top, Height = 74, BackColor = Theme.Bg };
        pageTitle = new Label { Text = "概览", Left = 0, Top = 16, AutoSize = true, ForeColor = Theme.Text, Font = Theme.Page, BackColor = Theme.Bg };
        pageSub = new Label { Text = "", Left = 2, Top = 48, AutoSize = true, ForeColor = Theme.Faint, Font = Theme.Small, BackColor = Theme.Bg };
        head.Controls.AddRange(new Control[] { pageTitle, pageSub });

        pageHome = MakePage();
        pagePlayers = MakePage();
        pageWorld = MakePage();
        pageTunnel = MakePage();
        pageSetup = MakePage();

        BuildHome();
        BuildPlayers();
        BuildWorld();
        BuildTunnel();
        BuildSetup();

        pagesHost.Controls.Add(head);
        pagesHost.Controls.AddRange(new Control[] { pageHome, pagePlayers, pageWorld, pageTunnel, pageSetup });
        pagesHost.Controls.SetChildIndex(head, pagesHost.Controls.Count - 1);
        Controls.Add(pagesHost);
        ShowPage(0);
    }

    Panel MakePage()
    {
        return new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg, Visible = false, AutoScroll = false };
    }

    void ShowPage(int i)
    {
        var pages = new Panel[] { pageHome, pagePlayers, pageWorld, pageTunnel, pageSetup };
        var titles = new string[] { "概览", "玩家", "世界", "穿透", "设置" };
        var subs = new string[]
        {
            "服务器状态、一键启动、房间链接",
            "谁在线、踢人、封禁名单",
            "统一时间与天气，给所有人广播",
            "ChmlFrp 绑定账号、隧道、自动生成房间链接",
            "端口、人数、密码、公网地址"
        };
        for (int k = 0; k < pages.Length; k++) pages[k].Visible = k == i;
        for (int k = 0; k < navs.Count; k++)
        {
            navs[k].Selected = (int)navs[k].Tag == i;
            navs[k].Invalidate();
        }
        pageTitle.Text = titles[i];
        pageSub.Text = subs[i];
        if (i == 0) RefreshRoom();
        if (i == 1) { LoadPlayers(); LoadBans(); }
        if (i == 3) LoadChml();
        if (i == 4) LoadSettings();
    }

    // ─────────────────────────── 概览 ───────────────────────────
    void BuildHome()
    {
        stPlayers = new Stat { Cap = "在线人数", Value = "0 / 0", Sub = "实时（2 秒刷新）" };
        stCap = new Stat { Cap = "人数上限", Value = "-", Sub = "可在设置里热改", AccentBar = Theme.Ok };
        stLock = new Stat { Cap = "房间密码", Value = "未设置", Sub = "新加入需输入", AccentBar = Theme.Warn };
        stPub = new Stat { Cap = "加入地址", Value = "-", Sub = "局域网 / 公网", AccentBar = Color.FromArgb(120, 170, 255), ValueFont = new Font("Consolas", 11.5f, FontStyle.Bold) };
        stPlayers.Frac = 0f;

        actionCard = new Card { Fill = Theme.Card };
        var aTitle = new Label { Text = "一键操作", Left = 18, Top = 14, AutoSize = true, ForeColor = Theme.Muted, Font = Theme.Small, BackColor = Theme.Card };
        var oneClick = Big("一键开房", 18, 40, 152, 42, Theme.Accent);
        oneClick.Click += (s, e) => OneClick();
        startBtn = Small("启动服务器", 180, 40, 106, 42);
        startBtn.Click += (s, e) => ToggleServer();
        var copyInvite = Small("复制邀请", 294, 40, 104, 42);
        copyInvite.Click += (s, e) => CopyInvite();
        var save = Small("立即存档", 406, 40, 100, 42);
        save.Click += (s, e) => SaveState();
        var folder = Small("打开目录", 514, 40, 94, 42);
        folder.Click += (s, e) => { try { Process.Start("explorer.exe", dir); } catch { } };
        var restart = Small("重启", 616, 40, 78, 42);
        restart.Click += (s, e) => StopServer(() => StartServer());
        actionCard.Controls.AddRange(new Control[] { aTitle, oneClick, startBtn, copyInvite, save, folder, restart });

        roomCard = new Card { Fill = Theme.Card };
        var rTitle = new Label { Text = "房间链接", Left = 18, Top = 14, AutoSize = true, ForeColor = Theme.Muted, Font = Theme.Small, BackColor = Theme.Card };
        var c1 = new Label { Text = "局域网", Left = 18, Top = 48, AutoSize = true, ForeColor = Theme.Faint, Font = Theme.Small, BackColor = Theme.Card };
        lanVal = new Label { Text = "-", Left = 96, Top = 46, AutoSize = true, ForeColor = Theme.Text, Font = Theme.Mono, BackColor = Theme.Card };
        var c2 = new Label { Text = "公网", Left = 18, Top = 80, AutoSize = true, ForeColor = Theme.Faint, Font = Theme.Small, BackColor = Theme.Card };
        pubVal = new Label { Text = "未设置", Left = 96, Top = 78, AutoSize = true, ForeColor = Theme.Muted, Font = Theme.Mono, BackColor = Theme.Card };
        var c3 = new Label { Text = "链接", Left = 18, Top = 112, AutoSize = true, ForeColor = Theme.Faint, Font = Theme.Small, BackColor = Theme.Card };
        linkVal = new Label { Text = "-", Left = 96, Top = 110, AutoSize = true, ForeColor = Theme.AccentHi, Font = Theme.Mono, BackColor = Theme.Card };
        var rHint = new Label { Text = "把「邀请文本」发朋友：进游戏按 ~ 打开控制台，粘贴 connect 一行即可。", Left = 18, Top = 140, AutoSize = true, ForeColor = Theme.Faint, Font = Theme.Small, BackColor = Theme.Card };

        var copyLink = Small("复制链接", 0, 42, 96, 32);
        copyLink.Click += (s, e) => CopyLink();
        var copyText = Small("复制邀请文本", 0, 82, 116, 32);
        copyText.Click += (s, e) => CopyInvite();
        var openSetup = Small("设置公网地址", 0, 122, 116, 32);
        openSetup.Click += (s, e) => ShowPage(4);
        roomCard.Controls.AddRange(new Control[] { rTitle, c1, lanVal, c2, pubVal, c3, linkVal, rHint, copyLink, copyText, openSetup });

        homeFp = new Label { Text = "证书指纹：—", Left = 2, Top = 0, AutoSize = true, ForeColor = Theme.Faint, Font = Theme.Small, BackColor = Theme.Bg };
        homeVer = new Label { Text = "", Left = 2, Top = 0, AutoSize = true, ForeColor = Theme.Faint, Font = Theme.Small, BackColor = Theme.Bg };

        pageHome.Controls.AddRange(new Control[] { stPlayers, stCap, stLock, stPub, actionCard, roomCard, homeFp, homeVer });
        pageHome.Resize += (s, e) => LayoutHome(copyLink, copyText, openSetup);
    }

    void LayoutHome(Button copyLink, Button copyText, Button openSetup)
    {
        int W = pageHome.ClientSize.Width;
        int gap = 12;
        int cw = (W - gap * 3) / 4;
        int h = 96;
        stPlayers.SetBounds(0, 0, cw, h);
        stCap.SetBounds(cw + gap, 0, cw, h);
        stLock.SetBounds((cw + gap) * 2, 0, cw, h);
        stPub.SetBounds((cw + gap) * 3, 0, cw, h);

        actionCard.SetBounds(0, h + gap, W, 118);
        roomCard.SetBounds(0, h + gap + 118 + gap, W, 172);

        int bw = 116;
        copyLink.Left = W - bw - 18; copyLink.Top = 44;
        copyText.Left = W - bw - 18; copyText.Top = 82;
        openSetup.Left = W - bw - 18; openSetup.Top = 120;

        int fy = h + gap + 118 + gap + 172 + 12;
        homeFp.Top = fy;
        homeVer.Top = fy;
        homeVer.Left = W - homeVer.Width;
    }

    // ─────────────────────────── 玩家 ───────────────────────────
    void BuildPlayers()
    {
        playerHead = new Panel { BackColor = Theme.Bg };
        playerCount = new Label { Text = "0 人在线", Left = 2, Top = 6, AutoSize = true, ForeColor = Theme.Text, Font = Theme.H, BackColor = Theme.Bg };
        var hint = new Label { Text = "选中玩家可踢出或封禁；封禁写进 bans.json，重启也在。", Left = 120, Top = 8, AutoSize = true, ForeColor = Theme.Faint, Font = Theme.Small, BackColor = Theme.Bg };
        var refresh = Small("刷新", 0, 0, 84, 30);
        refresh.Click += (s, e) => LoadPlayers();
        playerHead.Controls.AddRange(new Control[] { playerCount, hint, refresh });

        playerList = new Panel { BackColor = Theme.Bg, AutoScroll = true };
        playerEmpty = new Label
        {
            Text = "还没有人进来 · 点「复制邀请」把链接发给朋友",
            Left = 8, Top = 20, AutoSize = true, ForeColor = Theme.Faint, Font = Theme.Small, BackColor = Theme.Bg
        };
        playerList.Controls.Add(playerEmpty);

        bansCard = new Card { Fill = Theme.Card };
        var bt = new Label { Text = "封禁名单（bans.json）", Left = 18, Top = 12, AutoSize = true, ForeColor = Theme.Muted, Font = Theme.Small, BackColor = Theme.Card };
        banList = new ListBox
        {
            Left = 18, Top = 36, Width = 520, Height = 92, BackColor = Theme.Card2,
            ForeColor = Theme.Text, BorderStyle = BorderStyle.None, Font = Theme.Small
        };
        banEmpty = new Label { Text = "名单是空的", Left = 26, Top = 42, AutoSize = true, ForeColor = Theme.Faint, Font = Theme.Small, BackColor = Theme.Card2 };
        var refreshBans = Small("刷新", 0, 0, 84, 30);
        refreshBans.Click += (s, e) => LoadBans();
        var unban = Small("解封选中", 0, 0, 100, 30);
        unban.Click += (s, e) => Unban();
        bansCard.Controls.AddRange(new Control[] { bt, banList, banEmpty, refreshBans, unban });
        banEmpty.BringToFront();

        pagePlayers.Controls.AddRange(new Control[] { playerHead, playerList, bansCard });
        pagePlayers.Resize += (s, e) => LayoutPlayers(refresh, refreshBans, unban);
    }

    void LayoutPlayers(Button refresh, Button refreshBans, Button unban)
    {
        int W = pagePlayers.ClientSize.Width;
        int H = pagePlayers.ClientSize.Height;
        playerHead.SetBounds(0, 0, W, 40);
        refresh.SetBounds(W - 92, 2, 84, 30);

        int bansH = 150;
        bansCard.SetBounds(0, Math.Max(220, H - bansH), W, bansH);
        playerList.SetBounds(0, 48, W, Math.Max(80, bansCard.Top - 60));

        int cw = bansCard.Width;
        banList.SetBounds(18, 38, Math.Max(200, cw - 236), 92);
        banEmpty.SetBounds(26, 42, 200, 20);
        refreshBans.SetBounds(cw - 200, 36, 84, 30);
        unban.SetBounds(cw - 200, 74, 100, 30);

        foreach (Control c in playerList.Controls)
            if (c is Card) c.Width = Math.Max(400, playerList.ClientSize.Width - 24);
    }

    // 玩家列表：控制通道在后台读，UI 只负责重建行，避免"点一下卡几秒"
    void LoadPlayers()
    {
        if (loadingPlayers || closing || playerList == null) return;
        loadingPlayers = true;
        Bg(() =>
        {
            List<Dictionary<string, object>> list = null;
            string err = null;
            try { list = CallList("players"); }
            catch (Exception ex) { err = ex.Message; }
            Ui(() =>
            {
                loadingPlayers = false;
                if (!closing) FillPlayers(list, err);
            });
        }, null);
    }

    void FillPlayers(List<Dictionary<string, object>> list, string err)
    {
        if (err != null || list == null)
        {
            playerCount.Text = "未连接";
            if (!playerList.Controls.Contains(playerEmpty)) playerList.Controls.Add(playerEmpty);
            playerEmpty.Visible = true;
            playerEmpty.Text = "读不到玩家列表：" + (err ?? "未知错误");
            return;
        }
        {
            playerCount.Text = list.Count + " 人在线";
            playerList.SuspendLayout();
            foreach (Control c in playerList.Controls) if (c != playerEmpty) c.Dispose();
            playerList.Controls.Clear();
            int y = 0;
            foreach (var p in list)
            {
                string id = p.ContainsKey("id") ? Convert.ToString(p["id"]) : "?";
                string name = p.ContainsKey("name") ? Convert.ToString(p["name"]) : "?";
                string key = p.ContainsKey("key") ? Convert.ToString(p["key"]) : "";
                string pos = p.ContainsKey("pos") ? Convert.ToString(p["pos"]) : "-";

                int w = Math.Max(400, playerList.ClientSize.Width - 24);
                var row = new Card { Left = 0, Top = y, Width = w, Height = 62, Fill = Theme.Card };
                var av = new Panel { Left = 14, Top = y + 13, Width = 36, Height = 36, BackColor = Theme.Card };
                av.Paint += (s, e) =>
                {
                    var g = e.Graphics;
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    using (var b = new SolidBrush(Theme.AccentSoft)) g.FillEllipse(b, 0, 0, 35, 35);
                    using (var b = new SolidBrush(Theme.AccentHi))
                    using (var f = new Font("Microsoft YaHei UI", 11f, FontStyle.Bold))
                    using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                        g.DrawString(name.Substring(0, 1), f, b, new RectangleF(0, 0, 36, 36), sf);
                };
                var nm = new Label { Text = name, Left = 62, Top = y + 10, AutoSize = true, ForeColor = Theme.Text, Font = Theme.H, BackColor = Theme.Card };
                var sub = new Label { Text = "#" + id + "  ·  " + (key.Length > 12 ? key.Substring(0, 12) : key) + "  ·  " + pos, Left = 62, Top = y + 33, AutoSize = true, ForeColor = Theme.Muted, Font = Theme.Small, BackColor = Theme.Card };
                var kick = Small("踢出", w - 168, y + 15, 70, 32);
                kick.Click += (s, e) => Do("kick", "#" + id, "踢出 #" + id);
                var ban = Small("封禁", w - 92, y + 15, 70, 32);
                ban.BackColor = Color.FromArgb(56, 28, 34);
                ban.ForeColor = Theme.Bad;
                ban.Click += (s, e) => Do("ban", "#" + id, "封禁 #" + id);
                playerList.Controls.AddRange(new Control[] { row, av, nm, sub, kick, ban });
                av.BringToFront(); nm.BringToFront(); sub.BringToFront(); kick.BringToFront(); ban.BringToFront();
                y += 70;
            }
            if (list.Count == 0)
            {
                playerList.Controls.Add(playerEmpty);
                playerEmpty.Visible = true;
                playerEmpty.Top = 8;
            }
            playerList.ResumeLayout();
            playerList.Invalidate(true);
        }
    }

    void LoadBans()
    {
        if (banList == null || loadingBans || closing) return;
        loadingBans = true;
        Bg(() =>
        {
            List<Dictionary<string, object>> arr = null;
            string err = null;
            try { arr = CallList("bans"); }
            catch (Exception ex) { err = ex.Message; }
            Ui(() =>
            {
                loadingBans = false;
                if (closing || banList == null) return;
                if (err != null) { banEmpty.Visible = banEmpty.Text.Length > 0 && banList.Items.Count == 0; return; }
                banList.Items.Clear();
                foreach (var b in arr)
                {
                    string key = b.ContainsKey("key") ? Convert.ToString(b["key"]) : "";
                    string name = b.ContainsKey("name") ? Convert.ToString(b["name"]) : "";
                    string reason = b.ContainsKey("reason") ? Convert.ToString(b["reason"]) : "";
                    banList.Items.Add(key + "   " + (name == "" ? "-" : name) + "   " + reason);
                }
                banEmpty.Visible = arr.Count == 0;
            });
        }, null);
    }

    void Unban()
    {
        if (banList == null || banList.SelectedItem == null) { Append("先在封禁名单里选一条"); return; }
        var key = banList.SelectedItem.ToString().Split(' ')[0];
        Bg(() =>
        {
            try
            {
                Call("unban", new Dictionary<string, object> { { "who", key } });
                Ui(() =>
                {
                    Append("已解封 " + (key.Length > 12 ? key.Substring(0, 12) + "…" : key));
                    LoadBans();
                });
            }
            catch (Exception e) { Append("解封失败：" + e.Message); }
        }, null);
    }

    void Do(string cmd, string who, string what)
    {
        Bg(() =>
        {
            try
            {
                Call(cmd, new Dictionary<string, object> { { "who", who }, { "reason", "by the manager" } });
                Ui(() => { Append(what + " 完成"); LoadPlayers(); });
            }
            catch (Exception e) { Append(what + " 失败：" + e.Message); }
        }, null);
    }

    // ─────────────────────────── 世界 ───────────────────────────
    void BuildWorld()
    {
        var c = new Card { Fill = Theme.Card };
        var t = new Label { Text = "世界（服务器统一：所有人同一时间、同一天气）", Left = 18, Top = 14, AutoSize = true, ForeColor = Theme.Muted, Font = Theme.Small, BackColor = Theme.Card };
        var l1 = new Label { Text = "时间 HH:MM", Left = 18, Top = 58, AutoSize = true, ForeColor = Theme.Text, Font = Theme.Body, BackColor = Theme.Card };
        timeBox = Field(120, 54, 110, "12:00");
        var l2 = new Label { Text = "天气", Left = 264, Top = 58, AutoSize = true, ForeColor = Theme.Text, Font = Theme.Body, BackColor = Theme.Card };
        weatherBox = Field(310, 54, 180, "");
        var l3 = new Label { Text = "rain / smog / clear / hex；空着 = 各人本地天气", Left = 310, Top = 86, AutoSize = true, ForeColor = Theme.Faint, Font = Theme.Small, BackColor = Theme.Card };
        ambientBox = new CheckBox
        {
            Text = "路人、车流（ambient）", Left = 18, Top = 116, Width = 240, Checked = true,
            ForeColor = Theme.Text, BackColor = Theme.Card, FlatStyle = FlatStyle.Flat, Font = Theme.Body
        };
        var apply = Big("应用世界", 18, 156, 132, 40, Theme.Accent);
        apply.Click += (s, e) => ApplyWorld();
        var saveBtn = Small("存档世界", 162, 156, 112, 40);
        saveBtn.Click += (s, e) => SaveState();

        var bc = new Card { Fill = Theme.Card };
        var bt = new Label { Text = "广播一条消息", Left = 18, Top = 14, AutoSize = true, ForeColor = Theme.Muted, Font = Theme.Small, BackColor = Theme.Card };
        sayBox = Field(18, 42, 520, "");
        var say = Small("发送", 552, 40, 92, 34);
        say.Click += (s, e) => Say();

        c.Controls.AddRange(new Control[] { t, l1, timeBox, l2, weatherBox, l3, ambientBox, apply, saveBtn });
        bc.Controls.AddRange(new Control[] { bt, sayBox, say });
        pageWorld.Controls.AddRange(new Control[] { c, bc });
        pageWorld.Resize += (s, e) =>
        {
            int W = pageWorld.ClientSize.Width;
            c.SetBounds(0, 0, W, 214);
            bc.SetBounds(0, 228, W, 104);
            sayBox.Width = Math.Max(200, W - 130);
            say.Left = sayBox.Right + 14;
        };
    }

    void ApplyWorld()
    {
        var ex = new Dictionary<string, object>();
        if (timeBox.Text.Trim().Length > 0) ex["time"] = timeBox.Text.Trim();
        if (weatherBox.Text.Trim().Length > 0) ex["weather"] = weatherBox.Text.Trim();
        ex["ambient"] = ambientBox.Checked;
        var label = timeBox.Text.Trim() + " " + weatherBox.Text.Trim();
        Bg(() =>
        {
            try { Call("world", ex); Ui(() => Append("世界已更新 " + label)); }
            catch (Exception e) { Append("改世界失败：" + e.Message); }
        }, null);
    }

    void SaveState()
    {
        Bg(() =>
        {
            try
            {
                var r = Call("save", null);
                var f = r.ContainsKey("file") ? Convert.ToString(r["file"]) : "world-state.json";
                Ui(() => Append("已存档：" + f, 3));
            }
            catch (Exception e) { Append("存档失败：" + e.Message, 2); }
        }, null);
    }

    void Say()
    {
        var t = sayBox.Text.Trim();
        if (t.Length == 0) return;
        sayBox.Clear();
        Bg(() =>
        {
            try { Call("say", new Dictionary<string, object> { { "text", t } }); Ui(() => Append("已广播")); }
            catch (Exception e) { Append("广播失败：" + e.Message); }
        }, null);
    }

    // ─────────────────────────── 穿透（ChmlFrp） ───────────────────────────
    // 版式：顶部「房间地址」主控条 → 左「我的隧道」→ 右上「账号」+ 右下「本机/手填」
    void BuildTunnel()
    {
        // ① 房间地址条
        chmlRoomCard = new Card { Fill = Theme.Card };
        var strip = new Panel { BackColor = Theme.Accent, Width = 3, Height = 44, Left = 1, Top = 22 };
        var roomCap = new Label
        {
            Text = "房间地址", Left = 20, Top = 14, AutoSize = true,
            ForeColor = Theme.Muted, Font = Theme.Small, BackColor = Theme.Card
        };
        chmlAddr = new Label
        {
            Text = "—", Left = 20, Top = 32, AutoSize = true, ForeColor = Theme.Text,
            Font = new Font("Consolas", 17f, FontStyle.Bold), BackColor = Theme.Card
        };
        chmlRoomHint = new Label
        {
            Text = "启动隧道后这里会自动变成可分享的地址", Left = 20, Top = 64, AutoSize = true,
            ForeColor = Theme.Faint, Font = Theme.Small, BackColor = Theme.Card
        };
        chmlCopyInvite = Big("复制邀请", 0, 24, 126, 40, Theme.Accent);
        chmlCopyInvite.Click += (s, e) => CopyInvite();
        chmlOpenRoom = Small("一键开房", 0, 24, 112, 40);
        chmlOpenRoom.Click += (s, e) => OneClick();
        chmlStopSrv = Small("停止服务器", 0, 24, 112, 40);
        chmlStopSrv.Click += (s, e) => StopServer();
        chmlRoomCard.Controls.AddRange(new Control[] { strip, roomCap, chmlAddr, chmlRoomHint, chmlCopyInvite, chmlOpenRoom, chmlStopSrv });

        // ② 我的隧道
        chmlTunCard = new Card { Fill = Theme.Card };
        var tTitle = new Label
        {
            Text = "我的隧道", Left = 16, Top = 12, AutoSize = true,
            ForeColor = Theme.Text, Font = Theme.H, BackColor = Theme.Card
        };
        chmlTunCap = new Label
        {
            Text = "SixM 联机必须 UDP", Left = 96, Top = 16, AutoSize = true,
            ForeColor = Theme.Faint, Font = Theme.Small, BackColor = Theme.Card
        };
        tRefresh = Small("刷新", 0, 12, 72, 28);
        tRefresh.Click += (s, e) => LoadChml();
        tNodes = Small("节点测速", 0, 12, 88, 28);
        tNodes.Click += (s, e) => OpenNodes();

        tunnelList = new ListBox
        {
            Left = 14, Top = 46, Width = 600, Height = 140,
            BackColor = Theme.Card, ForeColor = Theme.Text, BorderStyle = BorderStyle.None,
            DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = 40, IntegralHeight = false, Font = Theme.Body
        };
        tunnelList.DrawItem += DrawTunnelRow;
        tunnelList.DoubleClick += (s, e) => UseTunnel();
        tunnelList.SelectedIndexChanged += (s, e) => { tunnelList.Invalidate(); UpdateMetrics(); };
        tunnelList.Items.Add("（还没绑定 Token：先在右边粘 Token 点「绑定」，这里会出现你的隧道）");

        tUse = Big("用选中隧道", 0, 0, 122, 34, Theme.Accent);
        tUse.Click += (s, e) => UseTunnel();
        tStart = Small("启动 frpc", 0, 0, 100, 34);
        tStart.Click += (s, e) => StartFrpc();
        tStop = Small("停止 frpc", 0, 0, 100, 34);
        tStop.Click += (s, e) => StopFrpc();
        tCopy = Small("复制邀请文本", 0, 0, 124, 34);
        tCopy.Click += (s, e) => CopyInvite();

        tNodeL = new Label { Text = "节点", Left = 0, Top = 0, AutoSize = true, ForeColor = Theme.Faint, Font = Theme.Small, BackColor = Theme.Card };
        chmlNodeBox = Field(0, 0, 150, "");
        chmlNodeBox.Text = chmlNode;
        tPortL = new Label { Text = "外网", Left = 0, Top = 0, AutoSize = true, ForeColor = Theme.Faint, Font = Theme.Small, BackColor = Theme.Card };
        chmlPortBox = Field(0, 0, 70, "30120");
        tNameL = new Label { Text = "名字", Left = 0, Top = 0, AutoSize = true, ForeColor = Theme.Faint, Font = Theme.Small, BackColor = Theme.Card };
        chmlNameBox = Field(0, 0, 140, "sixm-room");
        tCreate = Small("新建 UDP 隧道", 0, 0, 120, 30);
        tCreate.Click += (s, e) => CreateTunnel();
        invCap = new Label
        {
            Text = "邀请命令（发给朋友，进游戏按 ~ 粘贴）", Left = 14, Top = 12, AutoSize = true,
            ForeColor = Theme.Muted, Font = Theme.Small, BackColor = Theme.Card2
        };
        invPreview = new Label
        {
            Text = "connect —", Left = 14, Top = 34, AutoSize = true, ForeColor = Theme.AccentHi,
            Font = new Font("Consolas", 11f), BackColor = Theme.Card2, MaximumSize = new Size(520, 22)
        };
        invWrap = new Panel { BackColor = Theme.Card2 };
        invWrap.Paint += (s, e) =>
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = Round.Path(new Rectangle(0, 0, invWrap.Width - 1, invWrap.Height - 1), 10))
            using (var pen = new Pen(Theme.Line)) e.Graphics.DrawPath(pen, path);
        };
        tunTip = new Label
        {
            Text = "双击隧道可选用　·　只有 UDP、且内网端口和服务器端口一致，朋友才连得上", Left = 14, AutoSize = true,
            ForeColor = Theme.Faint, Font = Theme.Small, BackColor = Theme.Card, MaximumSize = new Size(560, 34)
        };

        // 选中隧道的三项指标：延迟 / 在线 / frpc
        tunMetrics = new Panel { BackColor = Theme.Card2 };
        tunMetrics.Paint += (s, e) =>
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = Round.Path(new Rectangle(0, 0, tunMetrics.Width - 1, tunMetrics.Height - 1), 10))
            using (var pen = new Pen(Theme.Line)) e.Graphics.DrawPath(pen, path);
            using (var pen = new Pen(Theme.Line))
            {
                for (int i = 1; i < 3; i++)
                {
                    int x = tunMetrics.Width * i / 3;
                    e.Graphics.DrawLine(pen, x, 16, x, tunMetrics.Height - 16);
                }
            }
        };
        mMsCap = new Label { Text = "节点延迟", AutoSize = true, ForeColor = Theme.Faint, Font = Theme.Small, BackColor = Theme.Card2 };
        mMs = new Label { Text = "-- ms", AutoSize = true, ForeColor = Theme.Muted, Font = new Font("Consolas", 15f, FontStyle.Bold), BackColor = Theme.Card2 };
        mStateCap = new Label { Text = "在线状态", AutoSize = true, ForeColor = Theme.Faint, Font = Theme.Small, BackColor = Theme.Card2 };
        mState = new Label { Text = "—", AutoSize = true, ForeColor = Theme.Muted, Font = new Font("Consolas", 15f, FontStyle.Bold), BackColor = Theme.Card2 };
        mRunCap = new Label { Text = "frpc", AutoSize = true, ForeColor = Theme.Faint, Font = Theme.Small, BackColor = Theme.Card2 };
        mRun = new Label { Text = "未启动", AutoSize = true, ForeColor = Theme.Muted, Font = new Font("Consolas", 15f, FontStyle.Bold), BackColor = Theme.Card2 };
        tunMetrics.Controls.AddRange(new Control[] { mMsCap, mMs, mStateCap, mState, mRunCap, mRun });
        chmlTunCard.Controls.AddRange(new Control[] { tTitle, chmlTunCap, tRefresh, tNodes, tunnelList,
            tNodeL, chmlNodeBox, tPortL, chmlPortBox, tNameL, chmlNameBox, tCreate, tUse, tStart, tStop, tCopy, tunTip,
            tunMetrics });

        // ③ 账号
        chmlAccCard = new Card { Fill = Theme.Card };
        var aTitle = new Label
        {
            Text = "ChmlFrp 账号", Left = 16, Top = 12, AutoSize = true,
            ForeColor = Theme.Text, Font = Theme.H, BackColor = Theme.Card
        };
        chmlState = new Label
        {
            Text = "未登录", Left = 16, Top = 35, AutoSize = true,
            ForeColor = Theme.Faint, Font = Theme.Small, BackColor = Theme.Card
        };
        readLogin = Big("读取登录状态", 0, 58, 200, 38, Theme.Accent);
        readLogin.Click += (s, e) => ReadLogin();
        signIn = Small("登录账号", 0, 0, 120, 32);
        signIn.Click += (s, e) => SignIn();
        openPanelAcc = Small("打开面板", 0, 0, 108, 32);
        openPanelAcc.Click += (s, e) => OpenPanel();
        unbindBtn = Small("退出登录", 0, 0, 96, 30);
        unbindBtn.Click += (s, e) =>
        {
            chmlToken = ""; chmlUser = ""; chmlNode = "";
            chmlJwt = ""; chmlRefresh = ""; chmlLoginAt = "";
            DropAuth();
            tunnels.Clear(); tunnelList.Items.Clear();
            chmlState.Text = "未登录 · 点「读取登录状态」或「登录账号」";
            chmlState.ForeColor = Theme.Faint;
            chmlAddr.Text = "—";
            RefreshRoom();
            WriteManagerJson();
            Append("已退出 ChmlFrp，本机登录状态已清除");
        };
        tip = new Label
        {
            Text = "登录状态存本机 auth.json，重启自动恢复；票不外传。",
            Left = 16, AutoSize = true, ForeColor = Theme.Faint, Font = Theme.Small,
            BackColor = Theme.Card, Name = "chmlTip"
        };
        chmlAccCard.Controls.AddRange(new Control[] { aTitle, chmlState, readLogin, signIn, openPanelAcc, unbindBtn, tip });

        // ④ 本机启动器 / 手填地址：已按需求移除（不再显示在界面上）
        chmlPasteCard = new Card { Fill = Theme.Card };
        pasteBox = Field(0, 0, 200, "");
        pasteBtn = Small("解析并填入", 0, 0, 100, 26);
        pasteBtn.Click += (s, e) => ParsePasted();
        pasteCap = new Label { Text = "", AutoSize = true, BackColor = Theme.Card };
        readLauncherBtn = Small("读取本机启动器", 0, 0, 140, 32);
        readLauncherBtn.Click += (s, e) => ReadLauncher();
        followBtn = Small("跟随隧道端口", 0, 0, 132, 32);
        followBtn.Click += (s, e) => FollowTunnelPort();
        installFrpcBtn = Small("安装 / 修复 frpc", 0, 0, 140, 30);
        installFrpcBtn.Click += (s, e) => InstallFrpc();
        pasteHint = new Label { Text = "", AutoSize = true, BackColor = Theme.Card };

        // ⑤ 邀请命令（右栏底部）
        chmlInvCard = new Card { Fill = Theme.Card };
        var iTitle = new Label
        {
            Text = "邀请命令", Left = 16, Top = 12, AutoSize = true,
            ForeColor = Theme.Text, Font = Theme.H, BackColor = Theme.Card
        };
        chmlInvCard.Controls.AddRange(new Control[] { iTitle, invWrap });
        invWrap.Controls.Add(invCap);
        invWrap.Controls.Add(invPreview);
        invCap.BackColor = Theme.Card2;
        invCap.Text = "发给朋友，进游戏按 ~ 粘贴";
        invPreview.BackColor = Theme.Card;
        invPreview.Font = new Font("Consolas", 11f);

        pageTunnel.Controls.AddRange(new Control[] { chmlRoomCard, chmlTunCard, chmlAccCard, chmlInvCard });
        pageTunnel.Resize += (s, e) => LayoutTunnel();
    }

    void LayoutTunnel()
    {
        int W = pageTunnel.ClientSize.Width;
        int H = pageTunnel.ClientSize.Height;
        int gap = 12, roomH = 92;

        chmlRoomCard.SetBounds(0, 0, W, roomH);
        chmlCopyInvite.Left = W - 18 - 126;
        chmlStopSrv.Left = chmlCopyInvite.Left - 8 - 112;
        chmlOpenRoom.Left = chmlStopSrv.Left - 8 - 112;
        chmlAddr.MaximumSize = new Size(Math.Max(160, chmlOpenRoom.Left - 40), 30);

        int topY = roomH + gap;
        int colL = Math.Max(500, (int)(W * 0.57));
        if (W - colL - gap < 300) colL = Math.Max(360, W - 312);
        int rightW = W - colL - gap;
        int bodyH = H - topY;

        chmlTunCard.SetBounds(0, topY, colL, bodyH);
        int accH = 206;
        chmlAccCard.SetBounds(colL + gap, topY, rightW, accH);
        chmlInvCard.SetBounds(colL + gap, topY + accH + gap, rightW, Math.Max(104, bodyH - accH - gap));

        // 隧道卡：列表吃掉剩余高度，多几条隧道直接滚
        int tw = chmlTunCard.Width;
        tRefresh.Left = tw - 14 - 72;
        tNodes.Left = tRefresh.Left - 8 - 88;
        int listH = Math.Min(200, Math.Max(84, Math.Max(1, tunnelList.Items.Count) * 40 + 6));
        tunnelList.SetBounds(14, 46, tw - 28, listH);

        int formY = 46 + listH + 12;
        int x = 14;
        tNodeL.Left = x; tNodeL.Top = formY + 7; x += 30;
        chmlNodeBox.SetBounds(x, formY, Math.Min(150, Math.Max(96, tw / 4)), 26); x = chmlNodeBox.Right + 12;
        tPortL.Left = x; tPortL.Top = formY + 7; x += 30;
        chmlPortBox.SetBounds(x, formY, 62, 26); x = chmlPortBox.Right + 12;
        tNameL.Left = x; tNameL.Top = formY + 7; x += 30;
        int nameW = Math.Min(150, Math.Max(80, tw - x - 14 - 8 - 120));
        chmlNameBox.SetBounds(x, formY, nameW, 26);
        tCreate.SetBounds(tw - 14 - 120, formY - 2, 120, 30);

        int barY = formY + 40;
        x = 14;
        tUse.SetBounds(x, barY, 122, 34); x += 130;
        tStart.SetBounds(x, barY, 100, 34); x += 108;
        tStop.SetBounds(x, barY, 100, 34); x += 108;
        tCopy.SetBounds(x, barY, 124, 34);

        tunTip.Left = 14;
        tunTip.Top = barY + 44;
        tunTip.MaximumSize = new Size(tw - 28, 34);

        // 指标条：贴卡片底部，三列
        int metricsH = 84;
        tunMetrics.SetBounds(14, chmlTunCard.Height - metricsH - 14, tw - 28, metricsH);
        int mw = Math.Max(80, (tunMetrics.Width - 2) / 3);
        Label[] caps = { mMsCap, mStateCap, mRunCap };
        Label[] vals = { mMs, mState, mRun };
        for (int i = 0; i < 3; i++)
        {
            caps[i].Left = 16 + mw * i; caps[i].Top = 14;
            vals[i].Left = 15 + mw * i; vals[i].Top = 38;
        }

        // 邀请命令卡
        int iw = chmlInvCard.Width;
        invWrap.SetBounds(16, 40, iw - 32, Math.Max(48, chmlInvCard.Height - 56));
        invCap.Left = 14; invCap.Top = 8;
        invPreview.Left = 14; invPreview.Top = 30;
        invPreview.MaximumSize = new Size(iw - 60, 22);

        // 账号卡
        int aw = rightW;
        readLogin.SetBounds(16, 58, aw - 32, 38);
        signIn.SetBounds(16, 104, (aw - 40) / 2, 32);
        openPanelAcc.SetBounds(16 + signIn.Width + 8, 104, (aw - 40) - signIn.Width, 32);
        unbindBtn.SetBounds(16, 146, 96, 30);
        tip.Left = 16;
        tip.Top = 186;
        tip.MaximumSize = new Size(aw - 32, 40);
    }

    // 隧道行：类型胶囊 + 名字/状态 + 节点/内网→外网
    void DrawTunnelRow(object sender, DrawItemEventArgs e)
    {
        if (e.Index < 0) return;
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        bool sel = (e.State & DrawItemState.Selected) == DrawItemState.Selected;
        using (var b = new SolidBrush(sel ? Theme.Card3 : Theme.Card)) g.FillRectangle(b, e.Bounds);
        if (sel) using (var b = new SolidBrush(Theme.Accent)) g.FillRectangle(b, 0, e.Bounds.Y, 3, e.Bounds.Height);

        if (e.Index >= tunnels.Count)
        {
            TextRenderer.DrawText(g, Convert.ToString(tunnelList.Items[e.Index]), Theme.Small,
                new Rectangle(e.Bounds.X + 12, e.Bounds.Y, e.Bounds.Width - 24, e.Bounds.Height), Theme.Faint,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            return;
        }

        var t = tunnels[e.Index];
        var type = Chml.Str(t, "type").ToUpperInvariant();
        var name = Chml.Str(t, "name");
        var node = Chml.Str(t, "node");
        var local = Chml.Str(t, "localip") + ":" + Chml.Str(t, "nport");
        var addr = Chml.Addr(t);
        var state = Chml.Str(t, "state");
        bool usable = type == "UDP" && Chml.Str(t, "nport") == BindPort().ToString();

        var pill = new Rectangle(e.Bounds.X + 10, e.Bounds.Y + 10, 48, 20);
        var pc = type == "UDP" ? Theme.AccentHi : Theme.Muted;
        using (var path = Round.Path(pill, 6))
        {
            using (var b = new SolidBrush(Color.FromArgb(sel ? 56 : 34, pc))) g.FillPath(b, path);
            using (var pen = new Pen(Color.FromArgb(sel ? 140 : 88, pc))) g.DrawPath(pen, path);
        }
        TextRenderer.DrawText(g, type.Length > 0 ? type : "TCP", Theme.Mono, pill, pc,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

        TextRenderer.DrawText(g, (usable ? "★ " : "") + name, Theme.Body,
            new Rectangle(e.Bounds.X + 68, e.Bounds.Y + 4, Math.Max(40, e.Bounds.Width - 68 - 148), 20), Theme.Text,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);

        // 左：名字  右上：延迟 + 在线/离线  右下：frpc 运行状态
        int ms = t.ContainsKey("_ms") ? Convert.ToInt32(t["_ms"]) : -1;

        var lc = ms < 0 ? Theme.Faint : (ms <= 60 ? Theme.Ok : (ms <= 120 ? Theme.Warn : Theme.Bad));        var lt = ms < 0 ? "-- ms" : ms + " ms";
        TextRenderer.DrawText(g, lt, Theme.Mono, new Rectangle(e.Bounds.Right - 138, e.Bounds.Y + 4, 62, 20), lc,
            TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

        var sc = state == "local" ? Theme.AccentHi : (state == "online" ? Theme.Ok : Theme.Faint);
        var st = state == "local" ? "本机" : (state == "online" ? "在线" : "离线");
        TextRenderer.DrawText(g, st, Theme.Small, new Rectangle(e.Bounds.Right - 68, e.Bounds.Y + 4, 56, 20), sc,
            TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

        Color rc;
        var rt = RunState(t, out rc);
        TextRenderer.DrawText(g, rt, Theme.Small,
            new Rectangle(e.Bounds.Right - 78, e.Bounds.Y + 21, 66, 16), rc,
            TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

        TextRenderer.DrawText(g, node + "　" + local + " → " + addr, Theme.Small,
            new Rectangle(e.Bounds.X + 68, e.Bounds.Y + 21, e.Bounds.Width - 80, 16), Theme.Faint,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);

        using (var pen = new Pen(Color.FromArgb(16, 255, 255, 255)))
            g.DrawLine(pen, e.Bounds.X + 10, e.Bounds.Bottom - 1, e.Bounds.Right - 10, e.Bounds.Bottom - 1);
    }

    // 兜底：本目录 frpc.ini 已经有 server_addr / remote_port，直接换算房间地址
    bool ReadIniFallback()
    {
        try
        {
            var ini = Path.Combine(dir, "frpc.ini");
            if (!File.Exists(ini)) return false;
            var txt = File.ReadAllText(ini);
            var server = Rx(txt, "server_addr\\s*=\\s*([^\\r\\n]+)").Trim();
            var remote = Rx(txt, "remote_port\\s*=\\s*(\\d+)");
            var local = Rx(txt, "local_port\\s*=\\s*(\\d+)");
            if (server.Length == 0 || remote.Length == 0) return false;
            var addr = CleanAddr(server + ":" + remote);
            // 如果登录过账号，优先用隧道域名（比节点 IP 好记，换节点也不会失效）
            string domain = "";
            try
            {
                foreach (var t in tunnels)
                {
                    if (Chml.Str(t, "node_ip") != server) continue;
                    if (Chml.Str(t, "dorp") != remote) continue;
                    var dip = Chml.Str(t, "ip");
                    if (dip.Length > 0) { domain = dip; break; }
                }
            }
            catch { }
            if (domain.Length > 0) addr = CleanAddr(domain + ":" + remote);
            // 已经知道域名地址（同一端口）就别被 frpc.ini 里的节点 IP 覆盖
            if (IsDomainAddr(publicAddr) && SamePort(publicAddr, remote)) addr = publicAddr;
            publicAddr = addr;
            publicBox.Text = addr;
            var one = new Dictionary<string, object>();
            one["name"] = Rx(txt, "name\\s*=\\s*([^\\r\\n]+)").Trim();
            if (Convert.ToString(one["name"]).Length == 0) one["name"] = "本机 frpc.ini";
            one["type"] = "udp";
            one["nport"] = local.Length > 0 ? local : "";
            one["dorp"] = addr;
            one["ip"] = server;
            one["node"] = server;
            one["state"] = "local";
            FillTunnels(new List<Dictionary<string, object>> { one });
            if (tunnelList.Items.Count > 0) tunnelList.SelectedIndex = 0;
            RefreshRoom();
            WriteManagerJson();
            if (chmlAddr != null) { chmlAddr.Text = addr; chmlAddr.ForeColor = Theme.AccentHi; }
            Append("启动器没有配置文件，改用本目录 frpc.ini：" + addr + (local.Length > 0 ? "（内网 " + local + "）" : ""), 3);
            return true;
        }
        catch { return false; }
    }

    // 读本机 ChmlFrpLauncher 的 g_*.toml：免 Token、免 API，直接拿到隧道真实映射
    void ReadLauncher()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "net.chmlfrp.launcher");
        if (!Directory.Exists(root)) { if (ReadIniFallback()) return; Append("没找到启动器配置目录：" + root + "（先在 ChmlFrpLauncher 里登录一次）", 1); return; }
        var files = Directory.GetFiles(root, "g_*.toml");
        if (files.Length == 0)
        {
            // 启动器有时会把 g_*.toml 删掉（换隧道/重登），退回到本目录自己的 frpc.ini
            if (ReadIniFallback()) return;
            Append("启动器目录里没有 g_*.toml：先在 ChmlFrpLauncher 登录并启动过一次隧道", 1);
            return;
        }

        var list = new List<Dictionary<string, object>>();
        foreach (var f in files)
        {
            string server = "";
            string name = null, type = "", local = "", remote = "";
            foreach (var raw in File.ReadAllLines(f))
            {
                var l = raw.Trim();
                if (l.Length == 0 || l.StartsWith("#")) continue;
                if (l.StartsWith("[["))
                {
                    if (name != null)
                    {
                        var dd = new Dictionary<string, object>();
                        dd["name"] = name; dd["type"] = type; dd["nport"] = local;
                        dd["dorp"] = remote; dd["ip"] = server; dd["node"] = server; dd["state"] = "local";
                        list.Add(dd);
                    }
                    name = ""; type = ""; local = ""; remote = "";
                    continue;
                }
                if (l.StartsWith("[")) continue;
                int eq = l.IndexOf('=');
                if (eq <= 0) continue;
                var k = l.Substring(0, eq).Trim().Trim('"');
                var v = l.Substring(eq + 1).Trim().Trim('"');
                if (name == null)
                {
                    if (k.Equals("serverAddr", StringComparison.OrdinalIgnoreCase)) server = v;
                }
                else
                {
                    if (k == "name") name = v;
                    else if (k == "type") type = v;
                    else if (k == "localPort") local = v;
                    else if (k == "remotePort") remote = v;
                }
            }
            if (name != null)
            {
                var dd = new Dictionary<string, object>();
                dd["name"] = name; dd["type"] = type; dd["nport"] = local;
                dd["dorp"] = remote; dd["ip"] = server; dd["node"] = server; dd["state"] = "local";
                list.Add(dd);
            }
        }

        FillTunnels(list);
        chmlState.Text = "已读取本机启动器 · 隧道 " + tunnels.Count + " 条";
        chmlState.ForeColor = Theme.Ok;
        Append("从 ChmlFrpLauncher 读到 " + tunnels.Count + " 条隧道（" + root + "）", 3);
        if (list.Count == 0) Append("启动器里还没有隧道：在启动器里新建一条 UDP 隧道，内网端口填 " + BindPort(), 1);
        AutoUseBest(list);
    }

    // 让本机服务器端口跟随选中隧道的内网端口（隧道不用改，改服务器更省事）
    void FollowTunnelPort()
    {
        var t = SelectedTunnel();
        if (t == null) { Append("先选一条隧道", 1); return; }
        var lp = Chml.Str(t, "nport");
        if (lp.Length == 0 || !Regex.IsMatch(lp, @"^\d+$")) { Append("这条隧道没有内网端口信息", 2); return; }
        if (lp == BindPort().ToString()) { Append("端口已经一致：服务器就在 " + lp + "，直接「用选中隧道」即可", 1); return; }
        bindBox.Text = "0.0.0.0:" + lp;
        SaveSettings(true);
        Append("服务器端口已改为 " + lp + " 并重启，与隧道对齐", 3);
        UseTunnel();
    }

    // 兜底：不依赖 API，直接解析面板「配置文件」页复制出来的 frpc.ini
    void ParsePasted()
    {
        var raw = pasteBox.Text.Trim();
        if (raw.Length == 0) { Append("先把面板「配置文件」里的内容粘进来，或直接粘一行「域名:端口」", 1); return; }

        string server = "", remote = "", local = "", type = "";
        var lines = raw.Replace("\r", "").Split('\n');
        foreach (var l0 in lines)
        {
            var l = l0.Trim();
            if (l.Length == 0 || l.StartsWith("#") || l.StartsWith(";") || l.StartsWith("[")) continue;
            int eq = l.IndexOf('=');
            if (eq <= 0) continue;
            var k = l.Substring(0, eq).Trim().ToLowerInvariant();
            var v = l.Substring(eq + 1).Trim().Trim('"');
            if (k == "server_addr") server = v;
            else if (k == "remote_port") remote = v;
            else if (k == "local_port") local = v;
            else if (k == "type") type = v;
        }

        if (server.Length == 0)
        {
            // 只粘了一行连接地址
            var one = lines.Length > 0 ? lines[0].Trim() : "";
            if (one.IndexOf(':') > 0 && one.IndexOf('=') < 0)
            {
                publicAddr = CleanAddr(one);
                publicBox.Text = publicAddr;
                RefreshRoom();
                WriteManagerJson();
                chmlAddr.Text = JoinAddr();
                chmlAddr.ForeColor = Theme.AccentHi;
                Append("已从连接地址填入公网：" + JoinAddr(), 3);
                return;
            }
            Append("没解析到 server_addr：整段复制面板「配置文件 → Frpc.ini」，或直接粘「域名:端口」", 2);
            return;
        }

        if (remote.Length == 0 || !Regex.IsMatch(remote, @"^\d+$"))
        {
            Append("配置里没有 remote_port（HTTP/HTTPS 隧道请改用面板给的域名）", 2);
            return;
        }

        var addr = CleanAddr(server + ":" + remote);
        publicAddr = addr;
        publicBox.Text = addr;
        RefreshRoom();
        WriteManagerJson();

        chmlAddr.Text = addr;
        bool udp = type.Length == 0 || type.ToLowerInvariant() == "udp";
        bool portOk = local.Length == 0 || local == BindPort().ToString();
        if (!udp || !portOk)
        {
            chmlAddr.ForeColor = Theme.Warn;
            chmlAddr.Text = addr + "　⚠ 这段配置是 " + (type.Length == 0 ? "?" : type.ToUpperInvariant())
                + " / 本地 " + (local.Length == 0 ? "?" : local) + "，SixM 要 udp / 本地 " + BindPort();
            Append("警告：配置类型或本地端口不匹配（SixM 要 udp / 本地 " + BindPort() + "）", 1);
        }
        else
        {
            chmlAddr.ForeColor = Theme.AccentHi;
            Append("已解析 frpc.ini → 公网 " + addr + "，房间链接已更新", 3);
        }
    }

    Dictionary<string, object> SelectedTunnel()
    {
        int i = tunnelList != null ? tunnelList.SelectedIndex : -1;
        return i >= 0 && i < tunnels.Count ? tunnels[i] : null;
    }

    void LoadChml()
    {
        if (chmlToken.Length == 0 && chmlJwt.Length == 0)
        {
            if (chmlState != null) { chmlState.Text = "未登录 · 点「登录账号」再「读取登录状态」"; chmlState.ForeColor = Theme.Faint; }
            return;
        }
        var tk = chmlToken;
        var jwt = chmlJwt;
        if (chmlState != null) { chmlState.Text = "正在读取隧道…"; chmlState.ForeColor = Theme.Muted; }
        Bg(() =>
        {
            var list = jwt.Length > 0 ? Chml.TunnelsJwt(jwt) : Chml.Tunnels(tk);
            Ui(() =>
            {
                FillTunnels(list);
                chmlState.Text = (jwt.Length > 0 ? "已登录" : "已绑定") + " · UDP 隧道 " + tunnels.Count + " 条";
                chmlState.ForeColor = Theme.Ok;
            });
        }, ex => Ui(() =>
        {
            if (chmlState != null) { chmlState.Text = "读取失败：" + ex.Message; chmlState.ForeColor = Theme.Bad; }
        }));
    }

    void FillTunnels(List<Dictionary<string, object>> list)
    {
        // 只列 UDP：HTTP/HTTPS 隧道载不动游戏流量，留在列表里只会让人误选
        var udp = new List<Dictionary<string, object>>();
        foreach (var t in list)
            if (Chml.Str(t, "type").ToUpperInvariant() == "UDP") udp.Add(t);
        tunnels = udp;
        tunnelList.Items.Clear();
        foreach (var t in udp)
        {
            var type = Chml.Str(t, "type").ToUpperInvariant();
            var name = Chml.Str(t, "name");
            var node = Chml.Str(t, "node");
            var local = Chml.Str(t, "localip") + ":" + Chml.Str(t, "nport");
            var addr = Chml.Addr(t);
            var state = Chml.Str(t, "state");
            var ok = type == "UDP" && Chml.Str(t, "nport") == BindPort().ToString();
            tunnelList.Items.Add((ok ? "★ " : "! ") + "[" + type + "] " + name + "    " + node + "    " + local + " → " + addr + "    " + (state == "local" ? "本机" : (state == "online" ? "在线" : "离线")));
        }
        if (udp.Count == 0) tunnelList.Items.Add("（没有 UDP 隧道：HTTP 隧道 SixM 用不上，去面板新建一条 UDP，本地端口 " + BindPort() + "）");
        chmlNodeBox.Text = chmlNode;
        PreferDomainAddress();
        StartProbe();
        UpdateMetrics();
    }

    // 延迟/在线状态：列表按 12 秒轮询重测，不阻塞界面
    void StartProbe()
    {
        if (probe == null)
        {
            probe = new System.Windows.Forms.Timer { Interval = 12000 };
            probe.Tick += (s, e) => ProbeTunnels();
            probe.Start();
        }
        ProbeTunnels();
    }

    // 对每个 UDP 隧道测节点延迟（ICMP 两次取平均），同时看 frpc 有没有在跑
    void ProbeTunnels()
    {
        if (tunnels == null || tunnels.Count == 0) return;
        var snapshot = new List<Dictionary<string, object>>(tunnels);
        Bg(() =>
        {
            var hits = new List<KeyValuePair<Dictionary<string, object>, int>>();
            foreach (var t in snapshot)
            {
                int ms = -1;
                try
                {
                    var host = Chml.Str(t, "ip");
                    if (host.Trim().Length == 0)
                    {
                        var a = Chml.Addr(t);
                        int i = a.LastIndexOf(':');
                        host = i > 0 ? a.Substring(0, i) : a;
                    }
                    host = host.Trim();
                    if (host.Length > 0)
                    {
                        long sum = 0; int n = 0;
                        using (var pg = new System.Net.NetworkInformation.Ping())
                            for (int k = 0; k < 2; k++)
                            {
                                var r = pg.Send(host, 1200);
                                if (r != null && r.Status == System.Net.NetworkInformation.IPStatus.Success) { sum += r.RoundtripTime; n++; }
                            }
                        if (n > 0) ms = (int)(sum / n);
                    }
                }
                catch { }
                hits.Add(new KeyValuePair<Dictionary<string, object>, int>(t, ms));
            }
            bool frpcUp = false;
            try { frpcUp = Process.GetProcessesByName("frpc").Length > 0; } catch { }
            Ui(() =>
            {
                if (closing) return;
                foreach (var kv in hits) { kv.Key["_ms"] = kv.Value; kv.Key["_frpc"] = frpcUp; }
                if (tunnelList != null) tunnelList.Invalidate();
                UpdateMetrics();
            });
        }, null);
    }

    // 隧道运行态：frpc 在跑 + 正在用这条 + 面板说在线，才算"运行中"
    string RunState(Dictionary<string, object> t, out Color c)
    {
        bool frpcUp = t.ContainsKey("_frpc") && Convert.ToBoolean(t["_frpc"]);
        bool mine = usedTunnel.Length > 0 && usedTunnel == Chml.Str(t, "name");
        var state = Chml.Str(t, "state");
        if (frpcUp && mine && (state == "online" || state == "local")) { c = Theme.Ok; return "运行中"; }
        if (frpcUp && mine) { c = Theme.Warn; return "未连通"; }
        c = Theme.Faint; return "未启动";
    }

    // 把选中隧道的延迟/状态/frpc 同步到下方指标条
    void UpdateMetrics()
    {
        if (mMs == null) return;
        var t = SelectedTunnel();
        if (t == null)
        {
            mMs.Text = "-- ms"; mMs.ForeColor = Theme.Muted;
            mState.Text = "—"; mState.ForeColor = Theme.Muted;
            mRun.Text = "未启动"; mRun.ForeColor = Theme.Muted;
            return;
        }
        int ms = t.ContainsKey("_ms") ? Convert.ToInt32(t["_ms"]) : -1;
        mMs.Text = ms < 0 ? "-- ms" : ms + " ms";
        mMs.ForeColor = ms < 0 ? Theme.Muted : (ms <= 60 ? Theme.Ok : (ms <= 120 ? Theme.Warn : Theme.Bad));

        var state = Chml.Str(t, "state");
        mState.Text = state == "local" ? "本机" : (state == "online" ? "在线" : "离线");
        mState.ForeColor = state == "local" ? Theme.AccentHi : (state == "online" ? Theme.Ok : Theme.Faint);

        bool frpcUp = t.ContainsKey("_frpc") && Convert.ToBoolean(t["_frpc"]);
        Color rc;
        mRun.Text = RunState(t, out rc);
        mRun.ForeColor = rc;
    }

    static bool IsIpv4(string host)
    {
        var parts = host.Split('.');
        if (parts.Length != 4) return false;
        foreach (var p in parts)
        {
            int n;
            if (!int.TryParse(p, out n) || n < 0 || n > 255) return false;
        }
        return true;
    }

    // 房间地址优先用隧道域名：节点 IP 会变、也不好看
    void PreferDomainAddress()
    {
        try
        {
            string cur = publicAddr ?? "";
            int c = cur.LastIndexOf(':');
            string curHost = c > 0 ? cur.Substring(0, c) : cur;
            bool weak = curHost.Trim().Length == 0 || IsIpv4(curHost.Trim());
            if (!weak) return;
            foreach (var t in tunnels)
            {
                var a = Chml.Addr(t);
                if (a.Length == 0) continue;
                int i = a.LastIndexOf(':');
                var host = i > 0 ? a.Substring(0, i) : a;
                if (host.Trim().Length == 0 || IsIpv4(host.Trim())) continue;
                if (a == publicAddr) return;
                publicAddr = a;
                if (publicBox != null) publicBox.Text = a;
                if (chmlAddr != null) { chmlAddr.Text = JoinAddr(); chmlAddr.ForeColor = Theme.AccentHi; }
                RefreshRoom();
                WriteManagerJson();
                Append("房间地址已换成隧道域名：" + a + "（比节点 IP 稳）", 3);
                return;
            }
        }
        catch { }
    }

    // ── SSO 登录：浏览器里登录，然后从本机浏览器本地存储取 access_token ──
    static string ChromeExe()
    {
        var list = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Google\Chrome\Application\chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Google\Chrome\Application\chrome.exe"),
            Path.Combine(Environment.GetEnvironmentVariable("LOCALAPPDATA") ?? "", @"Google\Chrome\Application\chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Microsoft\Edge\Application\msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Microsoft\Edge\Application\msedge.exe")
        };
        foreach (var e in list) if (File.Exists(e)) return e;
        return "";
    }

    void SignIn()
    {
        // 用管理器自己的浏览器配置登录：登录票一定落在 dir\chml-login 里，
        // 读取时先扫这个目录，不再猜用户用的是哪个浏览器/哪个 profile。
        var prof = Path.Combine(dir, "chml-login");
        try { Directory.CreateDirectory(prof); } catch { }
        var exe = ChromeExe();
        if (exe.Length > 0)
        {
            try
            {
                Process.Start(exe, "--user-data-dir=\"" + prof + "\" " +
                    "--no-first-run --no-default-browser-check " +
                    "\"https://panel.chmlfrp.net/sign\"");
                Append("已用专用窗口打开面板登录页（数据存 " + prof + "）。登录完回这里点「读取登录状态」", 3);
                return;
            }
            catch (Exception e) { Append("启动浏览器失败：" + e.Message, 2); }
        }
        try
        {
            Process.Start("https://panel.chmlfrp.net/sign");
            Append("已用系统默认浏览器打开登录页。注意：若不是 Chrome/Edge，读票可能失败", 3);
        }
        catch (Exception e) { Append("打开浏览器失败：" + e.Message, 2); }
    }

    // 自动抢救：浏览器里本来就有账号会话，打开一次面板就会重发新票，再扫一遍即可
    string BootstrapFromBrowser(out string why)
    {
        why = "";
        var exe = ChromeExe();
        if (exe.Length == 0) { why = "没装 Chrome/Edge，无法自动读取"; return ""; }
        try
        {
            Process.Start(exe, "--new-window \"https://panel.chmlfrp.net/home\"");
            Thread.Sleep(7000);
        }
        catch (Exception e) { why = "打开浏览器失败：" + e.Message; return ""; }
        string where;
        var cands = FindBrowserRefreshTokens(out where);
        string last = "";
        foreach (var rt in cands)
        {
            try
            {
                var d = Chml.Refresh(rt);
                chmlJwt = Chml.Str(d, "access_token");
                var nrt = Chml.Str(d, "refresh_token");
                chmlRefresh = nrt.Length > 0 ? nrt : rt;
                return chmlJwt;
            }
            catch (Exception e) { last = e.Message; }
        }
        why = cands.Count > 0 ? "浏览器里的票还是过期（" + last + "），需要重新登录" : "浏览器里没有登录票";
        return "";
    }

    static string JwtPayload(string jwt)
    {
        try
        {
            var p = jwt.Split('.')[1].Replace('-', '+').Replace('_', '/');
            while (p.Length % 4 != 0) p += "=";
            return Encoding.UTF8.GetString(Convert.FromBase64String(p));
        }
        catch { return ""; }
    }

    static long JwtExp(string payload)
    {
        var m = System.Text.RegularExpressions.Regex.Match(payload, "\"exp\"\\s*:\\s*(\\d+)");
        return m.Success ? long.Parse(m.Groups[1].Value) : 0;
    }

    // 窗口刚出来就显示「记住了哪个账号」，不等网络；有票才算已登录，没票就提示绑定
    void SeedLoginUi()
    {
        if (chmlState == null) return;
        var who = chmlUser.Length > 0 ? " " + chmlUser : "";
        if (chmlRefresh.Length > 0 || chmlJwt.Length > 0)
        {
            chmlState.Text = "已记住登录" + who + " · 正在同步隧道…";
            chmlState.ForeColor = Theme.Ok;
            if (chmlLoginAt.Length > 0) chmlState.Tag = chmlLoginAt;
        }
        else if (chmlToken.Length > 0)
        {
            chmlState.Text = "已绑定 Token · 正在读取隧道…";
            chmlState.ForeColor = Theme.Muted;
        }
    }

    string LoginCaption()
    {
        return "已登录" + (chmlUser.Length > 0 ? " " + chmlUser : "");
    }

    // 登录票即时落盘：refresh_token 是一次性轮换，换完不写文件就等于把登录状态丢掉了
    // 单独存 auth.json（不跟 manager.json 混在一起），这样别的窗口/旧进程写配置也顶不掉登录
    void SaveAuth()
    {
        try
        {
            var f = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "auth.json");
            var tmp = f + ".tmp";
            var d = new Dictionary<string, object>();
            d["jwt"] = chmlJwt;
            d["refresh"] = chmlRefresh;
            d["user"] = chmlUser;
            d["at"] = chmlLoginAt;
            d["saved"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            File.WriteAllText(tmp, new JavaScriptSerializer().Serialize(d));
            if (File.Exists(f)) File.Delete(f);
            File.Move(tmp, f);
        }
        catch { }
    }

    void LoadAuth()
    {
        try
        {
            var f = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "auth.json");
            if (!File.Exists(f)) return;   // 老版本只写在 manager.json 里，走那边的兼容读取
            var j = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(f));
            if (j.ContainsKey("jwt")) chmlJwt = Convert.ToString(j["jwt"]);
            if (j.ContainsKey("refresh")) chmlRefresh = Convert.ToString(j["refresh"]);
            if (j.ContainsKey("user")) chmlUser = Convert.ToString(j["user"]);
            if (j.ContainsKey("at")) chmlLoginAt = Convert.ToString(j["at"]);
        }
        catch { }
    }

    void DropAuth()
    {
        try
        {
            var f = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "auth.json");
            if (File.Exists(f)) File.Delete(f);
        }
        catch { }
    }

    // 拿到一个可用的 access_token：本地票 → refresh 续期 → 浏览器 localStorage 里的 refresh_token
    // 启动时静默续期：只用手里的 refresh_token，不弹浏览器
    void AutoRenew()
    {
        try
        {
            var d = Chml.Refresh(chmlRefresh);
            chmlJwt = Chml.Str(d, "access_token");
            var nrt = Chml.Str(d, "refresh_token");
            if (nrt.Length > 0) chmlRefresh = nrt;
            chmlLoginAt = DateTime.Now.ToString("MM-dd HH:mm");
            SaveAuth();      // 先存盘：后面就算拉隧道失败，登录也不会丢
            List<Dictionary<string, object>> list = null;
            string err = "";
            try { list = Chml.TunnelsJwt(chmlJwt); } catch (Exception e2) { err = e2.Message; }
            var got = list;
            Ui(() =>
            {
                if (got != null) { FillTunnels(got); AutoUseBest(got); }
                chmlState.Text = LoginCaption() + (got != null ? " · UDP 隧道 " + tunnels.Count + " 条" : " · 隧道读取失败，点刷新");
                chmlState.ForeColor = got != null ? Theme.Ok : Theme.Warn;
                chmlState.Tag = chmlLoginAt;
                Append("已用本机保存的登录状态恢复" + (chmlUser.Length > 0 ? "（" + chmlUser + "）" : "") +
                       "，读到 UDP 隧道 " + tunnels.Count + " 条" + (err.Length > 0 ? "；隧道列表失败：" + err : ""), 3);
            });
        }
        catch (Exception e)
        {
            Ui(() =>
            {
                var who = chmlUser.Length > 0 ? " " + chmlUser : "";
                chmlState.Text = "已记住登录" + who + " · 票已过期，点「读取登录状态」";
                chmlState.ForeColor = Theme.Warn;
            });
            Append("自动续期没成功（登录信息仍保留在 manager.json，点「读取登录状态」重新取票）：" + e.Message, 1);
        }
    }

    void ReadLogin()
    {
        chmlState.Text = "正在读取登录状态…";
        chmlState.ForeColor = Theme.Muted;
        Bg(() =>
        {
            string why = "";
            var jwt = EnsureJwt(out why);
            if (jwt.Length == 0)
            {
                Ui(() =>
                {
                    chmlState.Text = why.Length > 0 ? why : "没读到登录状态";
                    chmlState.ForeColor = Theme.Bad;
                    Append("登录没打通：" + why + " —— 点「登录账号」（会开一个专用窗口），在里面登录后回来再点「读取登录状态」", 1);
                });
                return;
            }
            string who = "";
            List<Dictionary<string, object>> list = null;
            try
            {
                var info = Chml.UserInfoJwt(jwt);
                if (info != null) who = Chml.Str(info, "username");
                list = Chml.TunnelsJwt(jwt);
            }
            catch (Exception e)
            {
                Ui(() =>
                {
                    chmlState.Text = "登录票无效/已过期";
                    chmlState.ForeColor = Theme.Bad;
                    Append("用登录票调 API 失败：" + e.Message, 2);
                });
                return;
            }
            chmlJwt = jwt;
            if (who.Length > 0) chmlUser = who;
            chmlLoginAt = DateTime.Now.ToString("MM-dd HH:mm");
            SaveAuth();      // 读到票立刻存盘，下次启动不用再点
            Ui(() =>
            {
                FillTunnels(list);
                chmlState.Text = LoginCaption() + " · UDP 隧道 " + tunnels.Count + " 条";
                chmlState.ForeColor = Theme.Ok;
                chmlState.Tag = chmlLoginAt;
                Append("账号已登录：" + (who.Length > 0 ? who : "已登录") + "，读到 UDP 隧道 " + tunnels.Count + " 条（含域名/外网端口）", 3);
                AutoUseBest(list);
            });
        }, ex => Append("读取登录状态失败：" + ex.Message, 2));
    }

    string EnsureJwt(out string why)
    {
        why = "";
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        // 1) 手里的 access_token 还没过期，验一下就能用
        if (chmlJwt.Length > 0 && JwtExp(JwtPayload(chmlJwt)) - now > 60)
        {
            try { Chml.UserInfoJwt(chmlJwt); return chmlJwt; }
            catch { }
        }

        // 2) 用手里的 refresh_token 续期（一次性轮换，换完必须存新的，否则下次就废）
        if (chmlRefresh.Length > 0)
        {
            try
            {
                var d = Chml.Refresh(chmlRefresh);
                chmlJwt = Chml.Str(d, "access_token");
                var nrt = Chml.Str(d, "refresh_token");
                if (nrt.Length > 0) chmlRefresh = nrt;
                return chmlJwt;
            }
            catch (Exception e)
            {
                why = "续期失败（" + e.Message + "）";
                // 只有服务端明确说票无效才清掉；网络抖一下不算，别把用户的登录状态自己抹了
                if (e.Message.IndexOf("invalid", StringComparison.OrdinalIgnoreCase) >= 0) chmlRefresh = "";
            }
        }

        // 3) 去浏览器 localStorage 里挖 refresh_token（可能有多份，逐个试）
        string where;
        var cands = FindBrowserRefreshTokens(out where);
        if (cands.Count == 0)
        {
            why = "浏览器里没找到 chmlfrp 的 refresh_token";
            return "";
        }
        string last = "";
        foreach (var rt in cands)
        {
            try
            {
                var d = Chml.Refresh(rt);
                chmlJwt = Chml.Str(d, "access_token");
                var nrt = Chml.Str(d, "refresh_token");
                chmlRefresh = nrt.Length > 0 ? nrt : rt;
                why = "";
                return chmlJwt;
            }
            catch (Exception e) { last = e.Message; }
        }
        // 4) 最后抢救：浏览器里通常还有账号会话，打开一次面板就会重发新票，再扫一遍
        var bt = BootstrapFromBrowser(out why);
        if (bt.Length > 0) return bt;
        if (why.Length == 0) why = "需要登录一次";
        return "";
    }

    // 扫 localStorage：面板把 {accessToken, refreshToken, expiresAt} 存成 JSON，取各文件最新的 refreshToken
    List<string> FindBrowserRefreshTokens(out string where)
    {
        where = "";
        var res = new List<string>();
        var dirs = new List<string>();
        dirs.Add(Path.Combine(dir, @"chml-login\Default\Local Storage\leveldb"));
        var roots = new List<string>();
        foreach (var v in new[] { "LOCALAPPDATA", "APPDATA" })
        {
            var b = Environment.GetEnvironmentVariable(v);
            if (string.IsNullOrEmpty(b)) continue;
            roots.Add(Path.Combine(b, @"Google\Chrome\User Data"));
            roots.Add(Path.Combine(b, @"Microsoft\Edge\User Data"));
            roots.Add(Path.Combine(b, @"Doubao\User Data"));
            roots.Add(Path.Combine(b, @"DoubaoBrowser\User Data"));
        }
        foreach (var root in roots)
        {
            if (!Directory.Exists(root)) continue;
            dirs.Add(Path.Combine(root, @"Local Storage\leveldb"));
            try { foreach (var d in Directory.GetDirectories(root)) dirs.Add(Path.Combine(d, @"Local Storage\leveldb")); } catch { }
        }

        foreach (var d in dirs)
        {
            if (!Directory.Exists(d)) continue;
            var files = new List<FileInfo>();
            try { files.AddRange(new DirectoryInfo(d).GetFiles("*.ldb")); files.AddRange(new DirectoryInfo(d).GetFiles("*.log")); } catch { continue; }
            files.Sort((a, b) => b.LastWriteTime.CompareTo(a.LastWriteTime));   // 新文件优先
            foreach (var fi in files)
            {
                try
                {
                    byte[] buf;
                    using (var fs = new FileStream(fi.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    using (var ms = new MemoryStream())
                    {
                        fs.CopyTo(ms);
                        buf = ms.ToArray();
                    }
                    var s = Encoding.GetEncoding(28591).GetString(buf);
                    var hits = System.Text.RegularExpressions.Regex.Matches(s, "\"refreshToken\":\"([A-Za-z0-9_\\-]{20,})\"");
                    if (hits.Count == 0) continue;
                    for (int i = hits.Count - 1; i >= 0; i--)   // 同一份日志里最后写入的最新
                    {
                        var rt = hits[i].Groups[1].Value;
                        if (!res.Contains(rt)) res.Add(rt);
                    }
                    if (where.Length == 0) where = fi.Name;
                }
                catch { }
            }
        }
        return res;
    }

    void BindChml(bool quiet)
    {
        var tk = chmlTokenBox.Text.Trim();
        if (tk.Length == 0) { if (!quiet) Append("先粘贴面板 Token（面板 → 个人信息 → Token）", 1); return; }
        chmlState.Text = "正在校验 Token…";
        chmlState.ForeColor = Theme.Muted;
        Bg(() =>
        {
            var list = chmlJwt.Length > 0 ? Chml.TunnelsJwt(chmlJwt) : Chml.Tunnels(tk);
            Ui(() =>
            {
                chmlToken = tk;
                WriteManagerJson();
                FillTunnels(list);
                chmlState.Text = "已绑定 · 隧道 " + list.Count + " 条";
                chmlState.ForeColor = Theme.Ok;
                Append("ChmlFrp 绑定成功，读到 " + tunnels.Count + " 条 UDP 隧道", 3);
                AutoUseBest(list);
            });
        }, ex => Ui(() =>
        {
            chmlState.Text = "绑定失败：" + ex.Message;
            chmlState.ForeColor = Theme.Bad;
            Append("ChmlFrp 绑定失败：" + ex.Message, 2);
        }));
    }

    // 绑定后自动挑一条「UDP + 本地端口 = 当前服务器端口」的隧道，免手点
    void AutoUseBest(List<Dictionary<string, object>> list)
    {
        // 列表里只放 UDP，下标必须按 tunnels（= 列表项）算；用原始 list 的下标会越界
        if (tunnels.Count == 0 || tunnelList == null) return;
        int pick = -1;
        for (int i = 0; i < tunnels.Count; i++)
        {
            if (Chml.Str(tunnels[i], "nport") == BindPort().ToString()) { pick = i; break; }
        }
        // 没有刚好对上端口的：若只有一条 UDP 隧道，也先套用（会给出端口不匹配的黄色提示）
        if (pick < 0 && tunnels.Count == 1) pick = 0;
        if (pick >= 0 && pick < tunnelList.Items.Count)
        {
            tunnelList.SelectedIndex = pick;
            UseTunnel();
            return;
        }
        if (tunnelList.Items.Count > 0) tunnelList.SelectedIndex = 0;
    }

    static bool IsDomainAddr(string a)
    {
        if (string.IsNullOrEmpty(a)) return false;
        int i = a.LastIndexOf(':');
        if (i <= 0) return false;
        var h = a.Substring(0, i);
        return h.IndexOf('.') > 0 && !IsIpv4(h);
    }

    static bool SamePort(string a, string port)
    {
        return !string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(port) && a.EndsWith(":" + port);
    }

    void UseTunnel()
    {
        var t = SelectedTunnel();
        if (t == null) { Append("先在列表里选一条隧道", 1); return; }
        var addr = Chml.Addr(t);
        if (addr.Length == 0) { Append("这条隧道没有可用地址（dorp/ip 为空）", 2); return; }
        // 已知域名地址、端口没变：别用节点 IP 把它换掉
        if (IsDomainAddr(publicAddr) && !IsDomainAddr(addr))
        {
            int c = addr.LastIndexOf(':'), p = publicAddr.LastIndexOf(':');
            if (c > 0 && p > 0 && addr.Substring(c + 1) == publicAddr.Substring(p + 1)) addr = publicAddr;
        }
        publicAddr = addr;
        publicBox.Text = addr;
        chmlNode = Chml.Str(t, "node");
        chmlNodeBox.Text = chmlNode;
        RefreshRoom();
        WriteManagerJson();

        var type = Chml.Str(t, "type").ToUpperInvariant();
        bool udp = type == "UDP";
        bool portOk = Chml.Str(t, "nport") == BindPort().ToString();
        chmlAddr.Text = addr;
        if (!udp || !portOk)
        {
            chmlAddr.ForeColor = Theme.Warn;
            chmlAddr.Text = addr + "　⚠ 这条隧道是 " + type + " / 本地 " + Chml.Str(t, "nport") + "，SixM 要 UDP / 本地 " + BindPort();
            Append("警告：这条隧道类型或本地端口不对，朋友可能连不上（SixM 要 UDP / 本地 " + BindPort() + "）", 1);
        }
        else
        {
            chmlAddr.ForeColor = Theme.AccentHi;
            Append("已用隧道「" + Chml.Str(t, "name") + "」→ " + addr + "，房间链接已更新", 3);
        }
        usedTunnel = Chml.Str(t, "name");
        UpdateMetrics();
        if (tunnelList != null) tunnelList.Invalidate();
        if (pageHome != null) pageHome.Invalidate(true);
    }

    void CreateTunnel()
    {
        if (chmlToken.Length == 0) { Append("先绑定 Token 才能建隧道", 1); return; }
        var node = chmlNodeBox.Text.Trim();
        if (node.Length == 0) { Append("填节点名（照抄你已有隧道的节点，如「湖北襄阳电信」）", 1); return; }
        var name = chmlNameBox.Text.Trim();
        if (name.Length == 0) name = "sixm-room";
        int rp;
        if (!int.TryParse(chmlPortBox.Text.Trim(), out rp) || rp < 1) { Append("外网端口要填数字（10000~65535 之间更保险）", 1); return; }
        int lp = BindPort();
        Append("正在创建 UDP 隧道 " + name + "（本地 " + lp + " → 外网 " + rp + "）…");
        var tk = chmlToken;
        Bg(() =>
        {
            Chml.CreateTunnel(tk, name, node, lp, rp);
            var list = Chml.Tunnels(tk);
            Ui(() =>
            {
                FillTunnels(list);
                chmlNode = node;
                Append("隧道已创建：" + name, 3);
                AutoUseBest(list);
            });
        }, ex => Append("创建隧道失败：" + ex.Message, 2));
    }

    bool LauncherRunning()
    {
        try { return Process.GetProcessesByName("ChmlFrpLauncher").Length > 0; } catch { return false; }
    }

    // 从本机启动器 g_*.toml 转 frpc.ini（官方 frpc 0.51.2 实测可直接登录 ChmlFrp 节点）
    bool BuildIniFromLauncher(string outPath)
    {
        try
        {
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "net.chmlfrp.launcher");
            if (!Directory.Exists(root)) return false;
            var files = Directory.GetFiles(root, "g_*.toml");
            if (files.Length == 0) return false;
            var txt = File.ReadAllText(files[0]);
            string addr = Rx(txt, "serverAddr\\s*=\\s*\"([^\"]+)\"");
            string port = Rx(txt, "serverPort\\s*=\\s*(\\d+)");
            string user = Rx(txt, "user\\s*=\\s*\"([^\"]+)\"");
            string tk = Rx(txt, "\\[auth\\]\\s*token\\s*=\\s*\"([^\"]+)\"");
            if (addr.Length == 0 || port.Length == 0) return false;
            var sb = new StringBuilder();
            sb.AppendLine("[common]");
            sb.AppendLine("server_addr = " + addr);
            sb.AppendLine("server_port = " + port);
            if (user.Length > 0) sb.AppendLine("user = " + user);
            sb.AppendLine("token = " + (tk.Length > 0 ? tk : "ChmlFrpToken"));
            sb.AppendLine("tls_enable = false");
            sb.AppendLine("tcp_mux = true");
            sb.AppendLine("pool_count = 5");
            var ms = System.Text.RegularExpressions.Regex.Matches(txt, "\\[\\[proxies\\]\\]([\\s\\S]*?)(?=\\[\\[|\\z)");
            int n = 0;
            foreach (System.Text.RegularExpressions.Match m in ms)
            {
                var body = m.Groups[1].Value;
                string name = Rx(body, "name\\s*=\\s*\"([^\"]+)\"");
                string type = Rx(body, "type\\s*=\\s*\"([^\"]+)\"");
                string lip = Rx(body, "localIP\\s*=\\s*\"([^\"]+)\"");
                string lp = Rx(body, "localPort\\s*=\\s*(\\d+)");
                string rp = Rx(body, "remotePort\\s*=\\s*(\\d+)");
                if (name.Length == 0 || lp.Length == 0) continue;
                sb.AppendLine();
                sb.AppendLine("[" + name + "]");
                sb.AppendLine("type = " + (type.Length > 0 ? type : "udp"));
                sb.AppendLine("local_ip = " + (lip.Length > 0 ? lip : "127.0.0.1"));
                sb.AppendLine("local_port = " + lp);
                if (rp.Length > 0) sb.AppendLine("remote_port = " + rp);
                n++;
            }
            if (n == 0) return false;
            File.WriteAllText(outPath, sb.ToString(), new UTF8Encoding(false));
            Append("已从本机启动器生成 frpc.ini（节点 " + addr + ":" + port + "，隧道 " + n + " 条）", 3);
            return true;
        }
        catch (Exception e) { Append("生成 frpc.ini 失败：" + e.Message, 2); return false; }
    }

    static string Rx(string text, string pattern)
    {
        var m = System.Text.RegularExpressions.Regex.Match(text, pattern);
        return m.Success ? m.Groups[1].Value : "";
    }

    void StartFrpc()
    {
        var ini = Path.Combine(dir, "frpc.ini");
        var exe = Path.Combine(dir, "frpc.exe");
        // A. 有 Token 且选了隧道：走 API 拉官方配置
        var t = SelectedTunnel();
        if (chmlToken.Length > 0 && t != null && !File.Exists(ini))
        {
            var tk = chmlToken;
            var node = Chml.Str(t, "node");
            var names = Chml.Str(t, "name");
            Bg(() =>
            {
                var cfg = Chml.ConfigText(tk, node, names);
                File.WriteAllText(ini, cfg, new UTF8Encoding(false));
                Ui(() => StartFrpc());
            }, ex => Append("拉取 frpc 配置失败（免费账号常见）：" + ex.Message + "；改用本机启动器转换", 1));
            return;
        }
        // B. 免 Token：从本机启动器配置转换
        if (!File.Exists(ini) && !BuildIniFromLauncher(ini))
        {
            Append("没有可用配置：先在 ChmlFrpLauncher 登录并启动过一次隧道（会生成 g_*.toml），再点这里", 1);
            return;
        }
        if (!File.Exists(exe))
        {
            Append("本目录没有 frpc.exe：点「安装 / 修复 frpc」自动下载官方 0.51.2（已实测能连 ChmlFrp 节点）", 1);
            return;
        }
        if (LauncherRunning())
            Append("提醒：ChmlFrpLauncher 正开着，同一条隧道会报 already exists；要么关掉启动器的隧道，要么就用它的", 1);
        try
        {
            var lp = 0;
            var mm = System.Text.RegularExpressions.Regex.Match(File.ReadAllText(ini), "local_port\\s*=\\s*(\\d+)");
            if (mm.Success) lp = int.Parse(mm.Groups[1].Value);
            if (lp > 0 && lp != BindPort())
                Append("警告：frpc 内网端口 " + lp + " ≠ 服务器端口 " + BindPort() + "，朋友会连不上（穿透页点「服务器跟随隧道端口」一键对齐）", 1);
        }
        catch { }
        LaunchFrpc(exe);
    }

    void LaunchFrpc(string path)
    {
        if (frpc != null && !frpc.HasExited) { Append("frpc 已经在跑了", 1); return; }
        var psi = new ProcessStartInfo(path, "-c frpc.ini");        psi.WorkingDirectory = dir;
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.RedirectStandardInput = true;
        psi.StandardOutputEncoding = Encoding.UTF8;
        psi.StandardErrorEncoding = Encoding.UTF8;
        try
        {
            frpc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            frpc.OutputDataReceived += (s, e) => { if (e.Data != null) Ui(() => Append("[frpc] " + e.Data)); };
            frpc.ErrorDataReceived += (s, e) => { if (e.Data != null) Ui(() => Append("[frpc] " + e.Data, 2)); };
            frpc.Exited += (s, e) => Ui(() => Append("frpc 已退出", 1));
            frpc.Start();
            frpc.BeginOutputReadLine();
            frpc.BeginErrorReadLine();
            Append("已启动 frpc（frpc.ini）", 3);
        }
        catch (Exception e) { Append("启动 frpc 失败：" + e.Message, 2); }
    }

    void StopFrpc()
    {
        try
        {
            if (frpc == null || frpc.HasExited) { Append("frpc 没在跑"); return; }
            try { frpc.StandardInput.WriteLine(""); frpc.StandardInput.Flush(); } catch { }
            if (!frpc.WaitForExit(1200)) frpc.Kill();
            Append("frpc 已停止", 3);
        }
        catch (Exception e) { Append("停止 frpc 失败：" + e.Message, 2); }
    }

    // ───────────── 一键开房：起服务器 → 读隧道 → 复制邀请 ─────────────
    void OneClick()
    {
        Append("一键开房：启动服务器…");
        if (proc == null || proc.HasExited) StartServer(); else StyleStart(true);
        var th = new Thread(() =>
        {
            for (int i = 0; i < 40; i++)
            {
                Thread.Sleep(250);
                try
                {
                    var p = Path.Combine(dir, "control.token");
                    if (File.Exists(p))
                    {
                        var t = File.ReadAllText(p).Trim();
                        if (t.Length > 0) { Ui(() => ReadToken()); break; }
                    }
                }
                catch { }
            }
            Ui(() =>
            {
                if (LauncherRunning())
                {
                    Append("检测到 ChmlFrpLauncher 在跑：直接用它的隧道映射（不用再起 frpc）", 3);
                    ReadLauncher();
                }
                else
                {
                    ReadLauncher();
                    StartFrpc();
                }
            });
            Thread.Sleep(900);
            Ui(() =>
            {
                if (publicAddr.Length > 0)
                {
                    try { Clipboard.SetText(InviteText()); } catch { }
                    Append("房间已开好 → " + publicAddr + "（邀请文本已复制，直接发朋友）", 3);
                }
                else
                    Append("服务器起来了，但还没拿到公网地址：去「穿透」页点「读取本机启动器」或手填", 1);
                Poll();
            });
        });
        th.IsBackground = true;
        th.Start();
    }

    // ─────────── 节点测速：本机隧道节点可测，全部节点可手动挑 ───────────
    void OpenNodes()
    {
        var rows = new List<NodePick.Row>();
        foreach (var hp in LocalNodeHosts())
        {
            var i = hp.LastIndexOf(':');
            var host = i > 0 ? hp.Substring(0, i) : hp;
            rows.Add(new NodePick.Row { Name = hp, Host = host, Area = "本机隧道所在节点", Group = "可测", Tag = "本机" });
        }
        var dlg = new NodePick(rows);
        var fake = Environment.GetEnvironmentVariable("SIXM_NODEFAKE");
        if (fake == "1" || fake == "2")
        {
            dlg.AddRows(new List<NodePick.Row>
            {
                new NodePick.Row { Name = "北京多线-2", Host = "82.157.204.254", Area = "中国北京", Group = "user", Tag = "UDP" },
                new NodePick.Row { Name = "中国香港", Host = "223.5.5.5", Area = "中国香港", Group = "vip", Tag = "UDP" },
                new NodePick.Row { Name = "河南新乡联通", Host = "1.1.1.1", Area = "中国河南新乡", Group = "vip", Tag = "UDP" },
                new NodePick.Row { Name = "美国洛杉矶", Host = "8.8.8.8", Area = "美国洛杉矶", Group = "user", Tag = "TCP" },
                new NodePick.Row { Name = "南京多线", Host = "119.29.29.29", Area = "中国江苏南京", Group = "user", Tag = "UDP" },
                new NodePick.Row { Name = "成都多线-2", Area = "中国四川成都", Group = "user", Tag = "UDP" },
                new NodePick.Row { Name = "成都多线-3", Area = "中国四川成都", Group = "user", Tag = "UDP" },
                new NodePick.Row { Name = "成都多线-5", Area = "中国四川成都", Group = "user", Tag = "UDP" },
                new NodePick.Row { Name = "德国法兰克福", Area = "德国黑森州法兰克福", Group = "vip", Tag = "UDP" },
                new NodePick.Row { Name = "福建泉州电信", Area = "中国福建泉州", Group = "vip", Tag = "UDP" }
            });
            if (Environment.GetEnvironmentVariable("SIXM_NODEFAKE") == "2")
            {
                var more = new List<NodePick.Row>();
                for (int k = 0; k < 22; k++)
                    more.Add(new NodePick.Row { Name = "样例节点-" + k, Area = "中国某地", Group = "user", Tag = "UDP" });
                dlg.AddRows(more);
            }
            dlg.Shown += (s, e) => dlg.AutoTest();
            if (dlg.ShowDialog(this) == DialogResult.OK && dlg.Chosen != null)
                chmlNodeBox.Text = dlg.Chosen.Name;
            return;
        }
        dlg.Shown += (s, e) =>
        {
            dlg.AutoTest();
            Bg(() =>
            {
                List<Dictionary<string, object>> all;
                try { all = Chml.Nodes(); }
                catch (Exception ex)
                {
                    Ui(() => Append("读节点表失败：" + ex.Message, 1));
                    return;
                }
                var jwt = chmlJwt;
                if (jwt.Length == 0 && chmlRefresh.Length > 0) { string w0; jwt = EnsureJwt(out w0); }

                // 免费账户拿不到 /nodeinfo（403），但隧道里带 node_ip：
                // 凡是我们有隧道的节点都能测；没隧道的节点只能列出来等会员
                var ipOf = new Dictionary<string, string>();
                if (jwt.Length > 0)
                {
                    try
                    {
                        foreach (var t in Chml.TunnelsJwt(jwt))
                        {
                            var nd = Chml.Str(t, "node");
                            var nip = Chml.Str(t, "node_ip");
                            if (nd.Length > 0 && nip.Length > 0 && !ipOf.ContainsKey(nd)) ipOf[nd] = nip;
                        }
                    }
                    catch { }
                }
                var add = new List<NodePick.Row>();
                int withIp = 0;
                foreach (var n in all)
                {
                    var udpRaw = Chml.Str(n, "udp");
                    bool udp = udpRaw == "true" || udpRaw == "1" || udpRaw.Equals("true", StringComparison.OrdinalIgnoreCase);
                    var name = Chml.Str(n, "name");
                    string ip = "";
                    if (ipOf.ContainsKey(name)) { ip = ipOf[name]; withIp++; }
                    add.Add(new NodePick.Row
                    {
                        Tag = udp ? "UDP" : "TCP",
                        Name = name,
                        Host = ip,
                        Area = Chml.Str(n, "area"),
                        Group = Chml.Str(n, "nodegroup")
                    });
                }
                Ui(() =>
                {
                    dlg.AddRows(add);
                    if (add.Count > 0) dlg.AutoTest();
                    if (jwt.Length == 0)
                        Append("节点表已加载 " + add.Count + " 个：没有登录票拿不到节点地址，只有「本机」那行能测（登录账号后可以全测）", 1);
                    else
                        Append("节点表已加载 " + add.Count + " 个，其中 " + withIp + " 个拿到地址，开始测速", 3);
                });
            }, null);
        };
        if (dlg.ShowDialog(this) == DialogResult.OK && dlg.Chosen != null)
        {
            chmlNodeBox.Text = dlg.Chosen.Name;
            Append("已选节点「" + dlg.Chosen.Name + "」：新建隧道会提交这个节点名（API 可用时生效）", 3);
        }
    }

    List<string> LocalNodeHosts()
    {
        var res = new List<string>();
        try
        {
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "net.chmlfrp.launcher");
            if (!Directory.Exists(root)) return res;
            foreach (var f in Directory.GetFiles(root, "g_*.toml"))
            {
                var txt = File.ReadAllText(f);
                var m = System.Text.RegularExpressions.Regex.Match(txt, "serverAddr\\s*=\\s*\"([^\"]+)\"");
                var p = System.Text.RegularExpressions.Regex.Match(txt, "serverPort\\s*=\\s*(\\d+)");
                if (!m.Success) continue;
                var hp = m.Groups[1].Value + ":" + (p.Success ? p.Groups[1].Value : "7200");
                if (!res.Contains(hp)) res.Add(hp);
            }
        }
        catch { }
        return res;
    }

    // ───────────── 安装 / 修复 frpc：一个文件夹内自足 ─────────────
    void InstallFrpc()
    {
        var exe = Path.Combine(dir, "frpc.exe");
        if (File.Exists(exe)) { Append("本目录已有 frpc.exe（" + new FileInfo(exe).Length / 1024 + " KB），无需安装", 3); return; }
        Append("开始安装 frpc：从 GitHub 下载官方 frp 0.51.2（约 12MB，实测可连 ChmlFrp 节点）…");
        Bg(() =>
        {
            var zip = Path.Combine(dir, "_frpc.zip");
            var tmp = Path.Combine(dir, "_frpc_tmp");
            var url = "https://github.com/fatedier/frp/releases/download/v0.51.2/frp_0.51.2_windows_amd64.zip";
            using (var wc = new WebClient())
            {
                wc.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
                wc.DownloadFile(url, zip);
            }
            var head = new byte[2];
            using (var fs = File.OpenRead(zip)) fs.Read(head, 0, 2);
            if (head[0] != 0x50 || head[1] != 0x4B)
                throw new Exception("下载回来的不是 zip（" + new FileInfo(zip).Length + " B），官方下载地址可能需要浏览器打开");
            if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
            Directory.CreateDirectory(tmp);
            var psi = new ProcessStartInfo("tar.exe", "-xf \"" + zip + "\" -C \"" + tmp + "\"");
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            using (var pr = Process.Start(psi)) pr.WaitForExit(60000);
            var found = Directory.GetFiles(tmp, "frpc.exe", SearchOption.AllDirectories);
            if (found.Length == 0) throw new Exception("zip 里没有 frpc.exe");
            File.Copy(found[0], exe, true);
            try { File.Delete(zip); Directory.Delete(tmp, true); } catch { }
            Ui(() => Append("frpc 安装完成：" + exe, 3));
        }, ex => Append("安装 frpc 失败：" + ex.Message + "（也可去 panel.chmlfrp.net → 软件下载 手动下载，把 frpc.exe 放本目录）", 2));
    }

    void OpenPanel()
    {
        try { Process.Start("https://panel.chmlfrp.net/user/profile"); } catch { }
        Append("已打开面板：个人信息页可以复制 Token");
    }

    void Bg(Action work, Action<Exception> fail)
    {
        var th = new Thread(() =>
        {
            try { work(); }
            catch (Exception e) { if (fail != null) Ui(() => fail(e)); else Ui(() => Append("操作失败：" + e.Message, 2)); }
        });
        th.IsBackground = true;
        th.Start();
    }

    // ─────────────────────────── 设置 ───────────────────────────
    void BuildSetup()
    {
        // 卡 1：服务器
        var a = new Card { Fill = Theme.Card };
        var at = new Label { Text = "服务器（写入 server.toml）", Left = 18, Top = 14, AutoSize = true, ForeColor = Theme.Muted, Font = Theme.Small, BackColor = Theme.Card };

        var l1 = new Label { Text = "监听地址（UDP）", Left = 18, Top = 54, AutoSize = true, ForeColor = Theme.Text, Font = Theme.Body, BackColor = Theme.Card };
        bindBox = Field(160, 50, 260, "0.0.0.0:30120");
        var l1b = new Label { Text = "改端口要「保存并重启」", Left = 430, Top = 54, AutoSize = true, ForeColor = Theme.Faint, Font = Theme.Small, BackColor = Theme.Card };

        var l2 = new Label { Text = "人数上限", Left = 18, Top = 94, AutoSize = true, ForeColor = Theme.Text, Font = Theme.Body, BackColor = Theme.Card };
        maxBox = new NumericUpDown
        {
            Left = 160, Top = 90, Width = 90, Minimum = 1, Maximum = 512, Value = 32,
            BackColor = Theme.Card2, ForeColor = Theme.Text, BorderStyle = BorderStyle.FixedSingle, Font = Theme.Body
        };
        var hot = Small("热改（不重启）", 264, 88, 132, 32);
        hot.Click += (s, e) => HotMax();

        var l3 = new Label { Text = "房间密码", Left = 18, Top = 134, AutoSize = true, ForeColor = Theme.Text, Font = Theme.Body, BackColor = Theme.Card };
        passwordBox = new TextBox
        {
            Left = 160, Top = 130, Width = 200, UseSystemPasswordChar = true, BackColor = Theme.Card2,
            ForeColor = Theme.Text, BorderStyle = BorderStyle.FixedSingle, Font = Theme.Body
        };
        passwordBox.TextChanged += (s, e) => RefreshRoom();
        var hotPw = Small("立即生效", 372, 128, 100, 32);
        hotPw.Click += (s, e) => HotPassword();

        var l4 = new Label { Text = "控制通道", Left = 18, Top = 174, AutoSize = true, ForeColor = Theme.Text, Font = Theme.Body, BackColor = Theme.Card };
        controlBox = Field(160, 170, 200, "127.0.0.1:30121");
        var l4b = new Label { Text = "只允许 127.0.0.1（管理器靠它踢人、改人数）", Left = 372, Top = 174, AutoSize = true, ForeColor = Theme.Faint, Font = Theme.Small, BackColor = Theme.Card };

        autoBox = new CheckBox
        {
            Text = "打开管理器就自动启动服务器", Left = 18, Top = 210, Width = 320, Checked = true,
            ForeColor = Theme.Text, BackColor = Theme.Card, FlatStyle = FlatStyle.Flat, Font = Theme.Body
        };
        a.Controls.AddRange(new Control[] { at, l1, bindBox, l1b, l2, maxBox, hot, l3, passwordBox, hotPw, l4, controlBox, l4b, autoBox });

        // 卡 2：公网 / 内网穿透
        var b = new Card { Fill = Theme.Card };
        var bt = new Label { Text = "公网地址 · 内网穿透（自动生成房间链接）", Left = 18, Top = 14, AutoSize = true, ForeColor = Theme.Muted, Font = Theme.Small, BackColor = Theme.Card };

        var l5 = new Label { Text = "公网地址", Left = 18, Top = 54, AutoSize = true, ForeColor = Theme.Text, Font = Theme.Body, BackColor = Theme.Card };
        publicBox = Field(160, 50, 300, "");
        publicBox.TextChanged += (s, e) => { publicAddr = publicBox.Text.Trim(); RefreshRoom(); };
        var probe = Small("探测内网 IP", 472, 48, 120, 32);
        probe.Click += (s, e) =>
        {
            var lan = LanAddr();
            Append("内网地址：" + lan + "（同一 WiFi 的朋友用这个）");
            try { Clipboard.SetText(lan); Append("已复制内网地址"); } catch { }
        };

        var l6 = new Label { Text = "房间名", Left = 18, Top = 94, AutoSize = true, ForeColor = Theme.Text, Font = Theme.Body, BackColor = Theme.Card };
        roomBox = Field(160, 90, 300, "SixM 房间");
        roomBox.TextChanged += (s, e) => { roomName = roomBox.Text.Trim(); RefreshRoom(); };

        var l7 = new Label
        {
            Text = "推荐用「穿透」页自动填；也可手填「域名:端口」（例 sixm.frp.net:30120），只填域名会自动补端口。",
            Left = 18, Top = 130, AutoSize = true, ForeColor = Theme.Faint, Font = Theme.Small, BackColor = Theme.Card
        };
        var l8 = new Label { Text = "本机内网：—", Left = 18, Top = 156, AutoSize = true, ForeColor = Theme.Muted, Font = Theme.Small, BackColor = Theme.Card, Name = "lanHint" };

        var save = Big("保存", 18, 186, 110, 40, Theme.Accent);
        save.Click += (s, e) => SaveSettings(false);
        var restartBtn = Small("保存并重启", 140, 186, 132, 40);
        restartBtn.Click += (s, e) => SaveSettings(true);
        var copyText2 = Small("复制邀请文本", 284, 186, 128, 40);
        copyText2.Click += (s, e) => CopyInvite();
        var goTunnel = Small("打开穿透页", 424, 186, 116, 40);
        goTunnel.Click += (s, e) => ShowPage(3);

        b.Controls.AddRange(new Control[] { bt, l5, publicBox, probe, l6, roomBox, l7, l8, save, restartBtn, copyText2, goTunnel });

        pageSetup.Controls.AddRange(new Control[] { a, b });
        pageSetup.Resize += (s, e) =>
        {
            int W = pageSetup.ClientSize.Width;
            a.SetBounds(0, 0, W, 244);
            b.SetBounds(0, 258, W, 236);
            l7.MaximumSize = new Size(Math.Max(300, W - 40), 0);
            l8.Text = "本机内网：" + LanAddr();
        };
    }

    void HotMax()
    {
        try
        {
            var r = Call("maxplayers", new Dictionary<string, object> { { "n", (int)maxBox.Value } });
            Append("人数上限已改为 " + Convert.ToString(r["max_players"]));
        }
        catch (Exception e) { Append("改人数失败：" + e.Message); }
    }

    void HotPassword()
    {
        var pw = passwordBox.Text.Trim();
        try
        {
            Call("password", new Dictionary<string, object> { { "password", pw } });
            Append(pw.Length == 0 ? "已取消密码：任何人都能进" : "已设置密码：新加入需要密码");
            RefreshRoom();
        }
        catch (Exception e) { Append("改密码失败：" + e.Message); }
    }

    // ─────────────────────────── 日志 ───────────────────────────
    void BuildLog()
    {
        logPanel = new Panel { Dock = DockStyle.Bottom, Height = 154, BackColor = Theme.Side };
        var bar = new Panel { Dock = DockStyle.Top, Height = 34, BackColor = Theme.Side };
        var t = new Label { Text = "服务器日志", Left = 26, Top = 9, AutoSize = true, ForeColor = Theme.Muted, Font = Theme.Small, BackColor = Theme.Side };
        var clear = new Label { Text = "清空", Dock = DockStyle.Right, Width = 64, TextAlign = ContentAlignment.MiddleCenter, ForeColor = Theme.Faint, Font = Theme.Small, BackColor = Theme.Side, Cursor = Cursors.Hand };
        clear.Click += (s, e) => { log.ClearAll(); };
        logToggle = new Label { Text = "收起 ▾", Dock = DockStyle.Right, Width = 76, TextAlign = ContentAlignment.MiddleCenter, ForeColor = Theme.Muted, Font = Theme.Small, BackColor = Theme.Side, Cursor = Cursors.Hand };
        logToggle.Click += (s, e) => CollapseLog(logPanel.Height > 50);
        bar.Controls.AddRange(new Control[] { t, logToggle, clear });

        var host = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Side, Padding = new Padding(24, 0, 22, 8) };
        log = new LogView { Dock = DockStyle.Fill };
        host.Controls.Add(log);
        logPanel.Controls.Add(host);
        logPanel.Controls.Add(bar);
        Controls.Add(logPanel);
    }

    void CollapseLog(bool collapse)
    {
        logPanel.Height = collapse ? 34 : 154;
        log.Visible = !collapse;
        logToggle.Text = collapse ? "展开 ▴" : "收起 ▾";
    }

    void Append(string line) { Append(line, 0); }

    void Append(string line, int level)
    {
        if (log == null) return;
        if (InvokeRequired) { Ui(() => Append(line, level)); return; }
        Color c = Color.FromArgb(186, 192, 206);
        if (level == 0)
        {
            var low = line.ToLowerInvariant();
            if (low.Contains("error") || low.Contains("fail") || line.Contains("失败") || line.Contains("错误")) c = Theme.Bad;
            else if (low.Contains("warn") || line.Contains("警告") || line.Contains("占用")) c = Theme.Warn;
            else if (low.Contains("started") || line.Contains("已启动") || line.Contains("完成")) c = Theme.Ok;
        }
        else if (level == 1) c = Theme.Warn;
        else if (level == 2) c = Theme.Bad;
        else if (level == 3) c = Theme.Ok;

        log.Add(DateTime.Now.ToString("HH:mm:ss"), line, c);
    }

    // ─────────────────────────── 启动 / 停止 ───────────────────────────
    void EnsureConfig()
    {
        var tomlPath = Path.Combine(dir, "server.toml");
        var exe = Path.Combine(dir, exeName);
        if (!File.Exists(exe)) { Append("找不到 " + exe + "：把 sixm-server.exe 和 SixM-Manager.exe 放同一目录", 2); return; }
        if (!File.Exists(tomlPath))
        {
            Append("首次运行：生成 server.toml 与 resources…");
            try
            {
                var psi = new ProcessStartInfo(exe, "init");
                psi.WorkingDirectory = dir; psi.UseShellExecute = false;
                psi.CreateNoWindow = true; psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
                psi.StandardOutputEncoding = Encoding.UTF8; psi.StandardErrorEncoding = Encoding.UTF8;
                var p = Process.Start(psi);
                string o = p.StandardOutput.ReadToEnd();
                string er = p.StandardError.ReadToEnd();
                p.WaitForExit(8000);
                if (o.Trim().Length > 0) Append(o.Trim());
                if (er.Trim().Length > 0) Append(er.Trim());
            }
            catch (Exception e) { Append("生成配置失败：" + e.Message, 2); }
        }
        var toml = Toml.Load(tomlPath);
        // control 必须写在第一个 [table] 之前，旧版本追加到 [list] 里会让服务器拒绝启动。
        toml.FixKey("control", toml.Get("control") ?? "127.0.0.1:30121", "管理器（SixM-Manager）的控制通道：只监听本机，JSON 行协议。");
        if (!toml.Has("bind")) toml.FixKey("bind", "0.0.0.0:30120", null);
        if (!toml.Has("max_players")) toml.FixNumber("max_players", 32);
        try { toml.Save(); }
        catch (Exception e) { Append("写 server.toml 失败：" + e.Message, 2); }
    }

    int BindPort()
    {
        var b = bindBox.Text.Trim();
        if (b.Length == 0) b = "0.0.0.0:30120";
        int i = b.LastIndexOf(':');
        int p;
        return i >= 0 && int.TryParse(b.Substring(i + 1), out p) ? p : 30120;
    }

    bool UdpPortFree(int port)
    {
        try { using (var u = new UdpClient(port)) { return true; } }
        catch { return false; }
    }

    void ToggleServer()
    {
        if (proc != null && !proc.HasExited) StopServer(); else StartServer();
    }

    void StartServer()
    {
        if (proc != null && !proc.HasExited) return;
        EnsureConfig();
        // 已经有一个服务器在跑（上次被强杀、管理器重启等）：直接接管控制通道，不再起第二个
        try
        {
            ReadToken();
            if (Token.Length > 0)
            {
                var st = Call("status", null);
                int np2 = st.ContainsKey("players") ? Convert.ToInt32(st["players"]) : 0;
                int mx2 = st.ContainsKey("max_players") ? Convert.ToInt32(st["max_players"]) : 0;
                attached = true;
                Append("检测到本目录已有服务器在运行，直接接管（不再启动第二个，也不会重复占端口）", 3);
                StyleStart(true);
                SetStatus(true, np2, mx2);
                Poll();
                return;
            }
        }
        catch { }
        var exe = Path.Combine(dir, exeName);
        if (!File.Exists(exe)) { Append("找不到 " + exe, 2); return; }
        int port = BindPort();
        if (!UdpPortFree(port))
            Append("UDP " + port + " 已被占用：可能有上一个 sixm-server 没退干净，先在任务管理器结束它", 1);

        var psi = new ProcessStartInfo(exe);
        psi.WorkingDirectory = dir;
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.RedirectStandardInput = true;
        psi.StandardOutputEncoding = Encoding.UTF8;
        psi.StandardErrorEncoding = Encoding.UTF8;
        try
        {
            proc = new Process();
            proc.StartInfo = psi;
            proc.EnableRaisingEvents = true;
            proc.OutputDataReceived += (s, e) => { if (e.Data != null) Ui(() => Append(e.Data)); };
            proc.ErrorDataReceived += (s, e) => { if (e.Data != null) Ui(() => Append(e.Data, 2)); };
            proc.Exited += (s, e) => Ui(() => { Append("服务器已退出", 1); SetStatus(false); });
            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            Append("启动 " + exeName + "（" + dir + "）", 3);
            StyleStart(true);
            var th = new Thread(() =>
            {
                for (int i = 0; i < 20; i++)
                {
                    Thread.Sleep(400);
                    var tok = Path.Combine(dir, "control.token");
                    if (File.Exists(tok))
                    {
                        Ui(() => { ReadToken(); Poll(); });
                        return;
                    }
                }
                Ui(() => Append("等不到 control.token：检查 server.toml 顶部的 control = \"127.0.0.1:30121\"", 1));
            });
            th.IsBackground = true;
            th.Start();
        }
        catch (Exception e) { Append("启动失败：" + e.Message, 2); }
    }

    // 停服放到后台：点完立刻有反馈，UI 不再等 WaitForExit
    void StopServer() { StopServer(null); }

    void StopServer(Action after)
    {
        Process p = null;
        try
        {
            if (attached || proc == null || proc.HasExited)
            {
                Append(attached ? "这个实例是接管来的：请到任务管理器结束 sixm-server.exe（管理器没有它的进程句柄）" : "服务器没在跑", attached ? 1 : 0);
                if (!attached) { StyleStart(false); SetStatus(false); }
                if (after != null) after();
                return;
            }
            p = proc;
            StyleStart(false);
            SetStatus(false);
            Append("正在停止服务器…");
            try { p.StandardInput.WriteLine("stop"); p.StandardInput.Flush(); } catch { }
        }
        catch (Exception e)
        {
            Append("停止失败：" + e.Message, 2);
            StyleStart(false);
            SetStatus(false);
            if (after != null) after();
            return;
        }

        Bg(() =>
        {
            try
            {
                if (!p.WaitForExit(1500)) p.Kill();
                if (!p.WaitForExit(1000)) { }
            }
            catch { }
            Ui(() =>
            {
                StyleStart(false);
                SetStatus(false);
                Append("服务器已停止", 3);
                if (after != null) after();
            });
        }, null);
    }

    void StyleStart(bool running)
    {
        if (startBtn == null) return;
        startBtn.Text = running ? "停止服务器" : "启动服务器";
        startBtn.BackColor = running ? Color.FromArgb(58, 26, 32) : Theme.Accent;
        startBtn.ForeColor = running ? Theme.Bad : Color.White;
    }

    void Ui(Action a)
    {
        try { if (IsHandleCreated && !IsDisposed) BeginInvoke(a); } catch { }
    }

    // ─────────────────────────── 控制通道 ───────────────────────────
    void ParseControl(string ctl)
    {
        if (string.IsNullOrWhiteSpace(ctl)) { ControlHost = "127.0.0.1"; ControlPort = 30121; return; }
        var parts = ctl.Split(':');
        ControlHost = parts[0].Trim();
        int p;
        ControlPort = parts.Length > 1 && int.TryParse(parts[1], out p) ? p : 30121;
    }

    void ReadToken()
    {
        var f = Path.Combine(dir, "control.token");
        Token = File.Exists(f) ? File.ReadAllText(f).Trim() : "";
    }

    object CallRaw(string cmd, Dictionary<string, object> extra)
    {
        if (Token.Length == 0) ReadToken();
        if (Token.Length == 0) throw new Exception("没有 control.token（server.toml 里 control 没开？）");
        var r = Ctl.Send(ControlHost, ControlPort, Token, cmd, extra, 1500);
        if (!Ctl.Ok(r)) throw new Exception(Ctl.Error(r));
        return Ctl.Result(r);
    }

    Dictionary<string, object> Call(string cmd, Dictionary<string, object> extra)
    {
        var o = CallRaw(cmd, extra);
        var d = o as Dictionary<string, object>;
        return d ?? new Dictionary<string, object>();
    }

    List<Dictionary<string, object>> CallList(string cmd)
    {
        var o = CallRaw(cmd, null);
        var list = new List<Dictionary<string, object>>();
        var arr = o as ArrayList;
        if (arr != null) foreach (var it in arr) { var d = it as Dictionary<string, object>; if (d != null) list.Add(d); }
        return list;
    }

    // 轮询放到后台线程：控制端口万一没响应（最多 1.5s），UI 也不会跟着僵住
    void Poll()
    {
        if (polling || closing) return;
        polling = true;
        Bg(() =>
        {
            Dictionary<string, object> st = null;
            try { st = Call("status", null); }
            catch (Exception) { }
            Ui(() =>
            {
                polling = false;
                if (closing) return;
                if (st == null) { SetStatus(false); return; }
                ApplyStatus(st);
                if (pagePlayers != null && pagePlayers.Visible) LoadPlayers();
            });
        }, null);
    }

    void ApplyStatus(Dictionary<string, object> st)
    {
        int np = st.ContainsKey("players") ? Convert.ToInt32(st["players"]) : 0;
        int mx = st.ContainsKey("max_players") ? Convert.ToInt32(st["max_players"]) : 0;
        string addr = st.ContainsKey("addr") ? Convert.ToString(st["addr"]) : "-";
        string fp = st.ContainsKey("fingerprint") ? Convert.ToString(st["fingerprint"]) : "";
        bool locked = st.ContainsKey("locked") && st["locked"] is bool && (bool)st["locked"];

        stPlayers.Value = np + " / " + mx;
        stPlayers.Frac = mx > 0 ? (float)np / mx : 0f;
        stCap.Value = mx.ToString();
        stLock.Value = locked ? "已设置" : "未设置";
        stLock.AccentBar = locked ? Theme.Ok : Theme.Warn;
        stLock.Invalidate();
        stPub.Value = JoinAddr();
        stPub.Invalidate();
        homeFp.Text = "证书指纹：" + (fp.Length > 40 ? fp.Substring(0, 40) + "…" : fp);
        SetStatus(true, np, mx);
    }

    void SetStatus(bool ok) { SetStatus(ok, 0, 0); }

    void SetStatus(bool ok, int np, int mx)
    {
        if (pill == null) return;
        if (ok)
        {
            pill.Set("在线  " + np + " / " + mx, publicAddr.Length > 0 ? "公网" : "局域网", Theme.Ok);
            if (proc != null && !proc.HasExited) StyleStart(true);
        }
        else
        {
            var running = proc != null && !proc.HasExited;
            pill.Set(running ? "启动中…" : "未连接", publicAddr.Length > 0 ? "公网" : "局域网", running ? Theme.Warn : Theme.Faint);
            if (!running) StyleStart(false);
        }
    }

    // ─────────────────────────── 房间链接 ───────────────────────────
    string LanIp()
    {
        try
        {
            var hs = Dns.GetHostAddresses(Dns.GetHostName());
            foreach (var a in hs)
            {
                if (a.AddressFamily != AddressFamily.InterNetwork) continue;
                var s = a.ToString();
                if (s.StartsWith("127.") || s.StartsWith("169.254")) continue;
                return s;
            }
        }
        catch { }
        return "127.0.0.1";
    }

    string LanAddr() { return LanIp() + ":" + BindPort(); }

    string CleanAddr(string v)
    {
        if (v == null) return "";
        var s = v.Trim();
        if (s.Length == 0) return "";
        s = s.Replace("http://", "").Replace("https://", "").Replace("udp://", "");
        int slash = s.IndexOf('/');
        if (slash > 0) s = s.Substring(0, slash);
        if (s.IndexOf(':') < 0) s = s + ":" + BindPort();
        return s;
    }

    string JoinAddr()
    {
        var p = CleanAddr(publicBox != null ? publicBox.Text : publicAddr);
        return p.Length > 0 ? p : LanAddr();
    }

    string RoomLink()
    {
        var pw = passwordBox != null ? passwordBox.Text.Trim() : "";
        var a = JoinAddr();
        return "sixm://" + a + (pw.Length > 0 ? "/?pw=" + Uri.EscapeDataString(pw) : "");
    }

    string InviteText()
    {
        var pw = passwordBox != null ? passwordBox.Text.Trim() : "";
        var a = JoinAddr();
        var sb = new StringBuilder();
        sb.AppendLine("【SixM 房间】" + (roomName.Length > 0 ? roomName : "SixM 房间"));
        sb.AppendLine("地址：" + a);
        sb.AppendLine("密码：" + (pw.Length > 0 ? pw : "无"));
        sb.AppendLine("版本：p11.155-cn");
        sb.AppendLine();
        sb.AppendLine("进游戏按 ~ 打开控制台，粘贴：");
        sb.Append("connect " + a + (pw.Length > 0 ? " " + pw : ""));
        return sb.ToString();
    }

    void RefreshRoom()
    {
        if (lanVal == null) return;
        lanVal.Text = LanAddr();
        var pub = CleanAddr(publicBox != null ? publicBox.Text : publicAddr);
        pubVal.Text = pub.Length > 0 ? pub : "未设置 · 只能局域网加入";
        pubVal.ForeColor = pub.Length > 0 ? Theme.Text : Theme.Muted;
        linkVal.Text = RoomLink();
        stPub.Value = pub.Length > 0 ? pub : "-";
        stPub.Invalidate();
        homeVer.Text = "本机内网 " + LanAddr() + " · 端口 " + BindPort();
        if (pill != null && pill.Line1.StartsWith("在线"))
            pill.Set(pill.Line1, pub.Length > 0 ? "公网" : "局域网", Theme.Ok);
        if (chmlRoomHint != null)
            chmlRoomHint.Text = "本机 " + LanAddr() + " · 换隧道后这里会自动更新";
        if (invPreview != null)
        {
            var ipp = CleanAddr(publicBox != null ? publicBox.Text : publicAddr);
            var pwv = passwordBox != null ? passwordBox.Text.Trim() : "";
            invPreview.Text = "connect " + (ipp.Length > 0 ? ipp : "<公网地址>") + (pwv.Length > 0 ? " " + pwv : "");
        }
        var lh = FindControl(pageSetup, "lanHint") as Label;
        if (lh != null) lh.Text = "本机内网：" + LanAddr() + (pub.Length > 0 ? "　公网：" + pub : "　（还没填公网地址）");
    }

    Control FindControl(Control root, string name)
    {
        foreach (Control c in root.Controls)
        {
            if (c.Name == name) return c;
            var r = FindControl(c, name);
            if (r != null) return r;
        }
        return null;
    }

    void CopyLink()
    {
        try { Clipboard.SetText(RoomLink()); Append("已复制房间链接：" + RoomLink(), 3); }
        catch (Exception e) { Append("复制失败：" + e.Message, 2); }
    }

    void CopyInvite()
    {
        try { Clipboard.SetText(InviteText()); Append("已复制邀请文本（含 connect 命令）", 3); }
        catch (Exception e) { Append("复制失败：" + e.Message, 2); }
    }

    // ─────────────────────────── 配置读写 ───────────────────────────
    void LoadSettings()
    {
        var toml = Toml.Load(Path.Combine(dir, "server.toml"));
        bindBox.Text = toml.Get("bind") ?? "0.0.0.0:30120";
        int n;
        var mp = toml.Get("max_players");
        maxBox.Value = mp != null && int.TryParse(mp, out n) ? Math.Max(1, Math.Min(512, n)) : 32;
        passwordBox.Text = toml.Get("password") ?? "";
        controlBox.Text = toml.Get("control") ?? "127.0.0.1:30121";
        roomBox.Text = roomName;
        publicBox.Text = publicAddr;
        ParseControl(controlBox.Text);
        autoBox.Checked = autoStart;
        stCap.Value = ((int)maxBox.Value).ToString();
        stLock.Value = passwordBox.Text.Trim().Length > 0 ? "已设置" : "未设置";
        stLock.AccentBar = passwordBox.Text.Trim().Length > 0 ? Theme.Ok : Theme.Warn;
        RefreshRoom();
    }

    void SaveSettings(bool andRestart)
    {
        try
        {
            var toml = Toml.Load(Path.Combine(dir, "server.toml"));
            toml.FixKey("bind", bindBox.Text.Trim(), null);
            toml.FixNumber("max_players", (int)maxBox.Value);
            if (passwordBox.Text.Trim().Length == 0) toml.FixKey("password", "", null);
            else toml.FixKey("password", passwordBox.Text.Trim(), "加入需要的密码（空或没有 = 任何人都能进）。");
            toml.FixKey("control", controlBox.Text.Trim(), "管理器的本机控制通道。");
            toml.Save();
            autoStart = autoBox.Checked;
            roomName = roomBox.Text.Trim().Length > 0 ? roomBox.Text.Trim() : "SixM 房间";
            publicAddr = publicBox.Text.Trim();
            WriteManagerJson();
            Append("已写入 server.toml / manager.json", 3);
            RefreshRoom();
            if (andRestart) StopServer(() => StartServer());
        }
        catch (Exception e) { Append("保存失败：" + e.Message, 2); }
    }

    void ReadManagerJson()
    {
        try
        {
            var cfg = Path.Combine(dir, "manager.json");
            if (!File.Exists(cfg)) return;
            var j = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(cfg));
            if (j.ContainsKey("dir")) dir = Convert.ToString(j["dir"]);
            if (j.ContainsKey("exe")) exeName = Convert.ToString(j["exe"]);
            if (j.ContainsKey("autostart")) autoStart = Convert.ToBoolean(j["autostart"]);
            if (j.ContainsKey("control")) ParseControl(Convert.ToString(j["control"]));
            if (j.ContainsKey("room")) roomName = Convert.ToString(j["room"]);
            if (j.ContainsKey("public")) publicAddr = Convert.ToString(j["public"]);
            if (j.ContainsKey("chmlToken")) chmlToken = Convert.ToString(j["chmlToken"]);
            if (j.ContainsKey("chmlJwt")) chmlJwt = Convert.ToString(j["chmlJwt"]);
            if (j.ContainsKey("chmlRefresh")) chmlRefresh = Convert.ToString(j["chmlRefresh"]);
            if (j.ContainsKey("chmlUser")) chmlUser = Convert.ToString(j["chmlUser"]);
            if (j.ContainsKey("chmlLoginAt")) chmlLoginAt = Convert.ToString(j["chmlLoginAt"]);
            if (j.ContainsKey("chmlNode")) chmlNode = Convert.ToString(j["chmlNode"]);
            if (j.ContainsKey("win") && j.ContainsKey("pos"))
            {
                var wh = Convert.ToString(j["win"]).Split('x');
                var xy = Convert.ToString(j["pos"]).Split(',');
                int w, h, x, y;
                if (wh.Length == 2 && xy.Length == 2 && int.TryParse(wh[0], out w) && int.TryParse(wh[1], out h)
                    && int.TryParse(xy[0], out x) && int.TryParse(xy[1], out y))
                {
                    var scr = Screen.PrimaryScreen.WorkingArea;
                    if (w >= 1000 && h >= 700 && x > -w && x < scr.Width && y > 0 && y < scr.Height)
                    {
                        Size = new Size(w, h);
                        StartPosition = FormStartPosition.Manual;
                        Location = new Point(x, y);
                    }
                }
            }
        }
        catch { }
        LoadAuth();   // 登录状态以 auth.json 为准（老版本写在 manager.json 里时也能读出来）
    }

    void WriteManagerJson()
    {
        try
        {
            var d = new Dictionary<string, object>();
            d["dir"] = dir;
            d["exe"] = exeName;
            d["autostart"] = autoStart;
            d["control"] = controlBox != null ? controlBox.Text.Trim() : "127.0.0.1:30121";
            d["room"] = roomName;
            d["public"] = publicAddr;
            d["chmlToken"] = chmlToken;
            d["chmlJwt"] = chmlJwt;
            d["chmlRefresh"] = chmlRefresh;
            d["chmlUser"] = chmlUser;
            d["chmlLoginAt"] = chmlLoginAt;
            d["chmlNode"] = chmlNode;
            var b = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            d["win"] = b.Width + "x" + b.Height;
            d["pos"] = b.X + "," + b.Y;
            File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "manager.json"), new JavaScriptSerializer().Serialize(d));
        }
        catch { }
    }

    // ─────────────────────────── 小工具 ───────────────────────────
    Button Small(string text, int x, int y, int w, int h)
    {
        var b = new Button();
        b.Text = text;
        b.SetBounds(x, y, w, h);
        b.FlatStyle = FlatStyle.Flat;
        b.BackColor = Theme.Card2;
        b.ForeColor = Theme.Text;
        b.Font = Theme.Body;
        b.Cursor = Cursors.Hand;
        b.FlatAppearance.BorderSize = 1;
        b.FlatAppearance.BorderColor = Theme.Line;
        b.FlatAppearance.MouseOverBackColor = Theme.Card3;
        b.FlatAppearance.MouseDownBackColor = Theme.Card3;
        return b;
    }

    Button Big(string text, int x, int y, int w, int h, Color fill)
    {
        var b = Small(text, x, y, w, h);
        b.BackColor = fill;
        b.ForeColor = Color.White;
        b.Font = Theme.H;
        b.FlatAppearance.BorderSize = 0;
        b.FlatAppearance.MouseOverBackColor = Theme.AccentHi;
        b.FlatAppearance.MouseDownBackColor = Theme.Accent;
        return b;
    }

    TextBox Field(int x, int y, int w, string text)
    {
        var t = new TextBox
        {
            Left = x, Top = y, Width = w, Text = text,
            BackColor = Theme.Card2, ForeColor = Theme.Text,
            BorderStyle = BorderStyle.FixedSingle, Font = Theme.Body
        };
        t.Height = 24;
        return t;
    }

    [STAThread]
    static void Main()
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (s, e) => Crash(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (s, e) => Crash(e.ExceptionObject as Exception);
        Application.Run(new Manager());
    }

    internal static void Crash(Exception ex)
    {
        try
        {
            var p = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "manager-crash.log");
            File.AppendAllText(p, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\r\n" + (ex == null ? "unknown" : ex.ToString()) + "\r\n\r\n", Encoding.UTF8);
        }
        catch { }
        try { MessageBox.Show("出错了，已写入 manager-crash.log：\r\n" + (ex == null ? "" : ex.Message), "SixM 控制台"); } catch { }
    }
}

static class Native
{
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern bool ReleaseCapture();
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
}






























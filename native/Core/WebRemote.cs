using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PulseWatch.Core
{
    /// <summary>
    /// Optional lightweight LAN web dashboard and remote control for phones, tablets and mini sensor screens.
    /// Uses TcpListener directly (no http.sys URL ACL needed, 0 threads and 0 MB while disabled).
    /// </summary>
    public sealed class WebRemote : IDisposable
    {
        private TcpListener? _listener;
        private CancellationTokenSource? _cts;
        private int _port;
        private List<PeripheralBattery> _cachedPeripherals = new();
        private DateTime _peripheralsAt = DateTime.MinValue;

        public bool Running => _listener != null;
        public int Port => _port;
        public string? LastError { get; private set; }

        public void Sync(WebRemoteConfig cfg)
        {
            int wantPort = Math.Clamp(cfg.Port, 1024, 65535);
            if (!cfg.Enabled)
            {
                Stop();
                LastError = null;
                return;
            }
            if (_listener != null && _port == wantPort) return;
            Stop();
            Start(wantPort);
        }

        private void Start(int port)
        {
            try
            {
                var cts = new CancellationTokenSource();
                var listener = new TcpListener(IPAddress.Any, port);
                listener.Start();
                _listener = listener;
                _cts = cts;
                _port = port;
                LastError = null;
                _ = AcceptLoopAsync(listener, cts.Token);
                Log.Info($"WebRemote listening on port {port}");
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                Log.Warn($"WebRemote start on {port} failed: {ex.Message}");
                Stop();
            }
        }

        public void Stop()
        {
            try { _cts?.Cancel(); } catch { }
            try { _listener?.Stop(); } catch { }
            _cts?.Dispose();
            _cts = null;
            _listener = null;
        }

        public void Dispose() => Stop();

        public static List<string> LocalUrls(int port)
        {
            var urls = new List<string>();
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                        continue;
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address))
                            urls.Add($"http://{ua.Address}:{port}");
                    }
                }
            }
            catch { }
            if (urls.Count == 0) urls.Add($"http://localhost:{port}");
            return urls;
        }

        private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(ct); }
                catch { break; }
                _ = HandleClientAsync(client, ct);
            }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
        {
            using (client)
            {
                client.ReceiveTimeout = 3000;
                client.SendTimeout = 3000;
                try
                {
                    using var stream = client.GetStream();
                    var buf = new byte[4096];
                    int read = await stream.ReadAsync(buf.AsMemory(0, buf.Length), ct);
                    if (read <= 0) return;

                    string req = Encoding.UTF8.GetString(buf, 0, read);
                    int lineEnd = req.IndexOf("\r\n", StringComparison.Ordinal);
                    if (lineEnd <= 0) return;
                    string[] first = req[..lineEnd].Split(' ');
                    if (first.Length < 2) return;

                    string method = first[0];
                    string rawTarget = first[1];
                    int qIdx = rawTarget.IndexOf('?');
                    string path = qIdx >= 0 ? rawTarget[..qIdx] : rawTarget;
                    string query = qIdx >= 0 ? rawTarget[(qIdx + 1)..] : "";

                    if (method == "GET" && (path == "/" || path == "/index.html"))
                    {
                        await WriteResponseAsync(stream, 200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(HtmlPage()), ct);
                        return;
                    }

                    WebRemoteConfig cfg;
                    lock (App.Config) cfg = new WebRemoteConfig { Enabled = App.Config.WebRemote.Enabled, Port = App.Config.WebRemote.Port, Pin = App.Config.WebRemote.Pin, AllowControl = App.Config.WebRemote.AllowControl };

                    if (!string.IsNullOrEmpty(cfg.Pin))
                    {
                        string provided = ExtractHeader(req, "X-PulseWatch-Pin");
                        if (!FixedEquals(provided, cfg.Pin))
                        {
                            await Task.Delay(400, ct);
                            await WriteJsonAsync(stream, 401, "{\"error\":\"pin_required\"}", ct);
                            return;
                        }
                    }

                    if (method == "GET" && path == "/api/live")
                    {
                        await WriteJsonAsync(stream, 200, BuildLiveJson(cfg.AllowControl), ct);
                        return;
                    }

                    if (method == "POST")
                    {
                        if (!cfg.AllowControl)
                        {
                            await WriteJsonAsync(stream, 403, "{\"error\":\"control_disabled\"}", ct);
                            return;
                        }
                        var qs = ParseQuery(query);
                        if (path == "/api/profile" && qs.TryGetValue("id", out var pid))
                        {
                            bool valid;
                            lock (App.Config) valid = App.Config.Profiles.Any(p => p.Id == pid);
                            if (!valid) { await WriteJsonAsync(stream, 400, "{\"error\":\"unknown_profile\"}", ct); return; }
                            MainWindow.Instance?.Dispatcher.BeginInvoke(() => MainWindow.Instance.SetProfile(pid));
                            await WriteJsonAsync(stream, 200, "{\"ok\":true}", ct);
                            return;
                        }
                        if (path == "/api/gpuslot" && qs.TryGetValue("slot", out var sStr) && int.TryParse(sStr, out int slot) && slot is >= 1 and <= 5)
                        {
                            MainWindow.Instance?.Dispatcher.BeginInvoke(() => MainWindow.Instance.Automation?.ApplyGpuSlot(slot));
                            await WriteJsonAsync(stream, 200, "{\"ok\":true}", ct);
                            return;
                        }
                        if (path == "/api/osd")
                        {
                            MainWindow.Instance?.Dispatcher.BeginInvoke(() => MainWindow.Instance.Automation?.ToggleOsd());
                            await WriteJsonAsync(stream, 200, "{\"ok\":true}", ct);
                            return;
                        }
                    }

                    await WriteJsonAsync(stream, 404, "{\"error\":\"not_found\"}", ct);
                }
                catch { }
            }
        }

        private string BuildLiveJson(bool allowControl)
        {
            var hub = App.Hub;
            float? Num(string s) { float v = hub.Value(s); return float.IsNaN(v) || float.IsInfinity(v) ? null : (float)Math.Round(v, 2); }

            string activeProfile;
            bool osdEnabled;
            bool[] ocSlots = new bool[5];
            List<(string id, string name)> profiles;
            lock (App.Config)
            {
                activeProfile = App.Config.ActiveProfileId;
                osdEnabled = App.Config.Osd.Enabled;
                for (int i = 0; i < 5; i++) ocSlots[i] = App.Config.Gpu.Slots[i] != null;
                profiles = App.Config.Profiles.Select(p => (p.Id, p.DisplayName)).ToList();
            }

            if ((DateTime.UtcNow - _peripheralsAt).TotalSeconds >= 15)
            {
                _peripheralsAt = DateTime.UtcNow;
                _cachedPeripherals = Peripherals.ReadAll();
            }

            float[] Hist(string alias)
            {
                var s = hub.Sensor(alias);
                if (s == null) return Array.Empty<float>();
                return s.History.Last(60).Select(x => float.IsNaN(x) ? -1f : (float)Math.Round(x, 1)).ToArray();
            }

            var fans = hub.Channels.Where(c => !App.Config.HiddenChannels.Contains(c.Id)).Select(c => new
            {
                id = c.Id,
                name = App.Config.ChannelLabels.TryGetValue(c.Id, out var lbl) && lbl.Length > 0 ? lbl : c.DefaultName,
                rpm = c.RpmSensorId != null ? Num(c.RpmSensorId) : null,
                pct = c.AppliedPct.HasValue ? (double?)Math.Round(c.AppliedPct.Value, 0) : (c.PctSensorId != null ? Num(c.PctSensorId) : null),
                auto = c.InAuto,
                emergency = c.Emergency
            }).ToList();

            var payload = new
            {
                host = Environment.MachineName,
                lang = L.Code,
                board = hub.BoardDisplay,
                gpuName = hub.Gpu?.Name ?? "",
                emergency = hub.Emergency,
                emergencyText = hub.Emergency ? hub.EmergencyText : "",
                allowControl,
                activeProfile,
                osd = osdEnabled,
                profiles = profiles.Select(p => new { id = p.id, name = p.name }),
                ocSlots,
                cpu = new { temp = Num("@cpu.temp"), ccd = Num("@cpu.ccd"), load = Num("@cpu.load"), power = Num("@cpu.power"), clock = Num("@cpu.clock") },
                gpu = new { temp = Num("@gpu.temp"), hotspot = Num("@gpu.hotspot"), vramTemp = Num("@gpu.memtemp"), load = Num("@gpu.load"), power = Num("@gpu.power"), clock = Num("@gpu.clock"), vramMb = Num("@gpu.vram") },
                sys = new { mbTemp = Num("@mb.temp"), nvmeTemp = Num("@nvme.temp"), ramLoad = Num("@ram.load"), ramUsed = Num("@ram.used"), netDown = Num("@net.down"), netUp = Num("@net.up"), batLevel = Num("@bat.level"), batPower = Num("@bat.power") },
                fans,
                peripherals = _cachedPeripherals.Where(p => p.Connected).Select(p => new { name = p.Name, pct = p.Percent, kind = p.Kind }),
                history = new { cpu = Hist("@cpu.temp"), gpu = Hist("@gpu.temp"), hot = Hist("@gpu.hotspot") }
            };

            return JsonSerializer.Serialize(payload);
        }

        private static string ExtractHeader(string req, string name)
        {
            foreach (var line in req.Split("\r\n"))
            {
                if (line.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase))
                    return line[(name.Length + 1)..].Trim();
            }
            return "";
        }

        private static Dictionary<string, string> ParseQuery(string query)
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = part.IndexOf('=');
                if (eq > 0) d[Uri.UnescapeDataString(part[..eq])] = Uri.UnescapeDataString(part[(eq + 1)..]);
            }
            return d;
        }

        private static bool FixedEquals(string a, string b)
        {
            var ba = Encoding.UTF8.GetBytes(a);
            var bb = Encoding.UTF8.GetBytes(b);
            return ba.Length == bb.Length && CryptographicOperations.FixedTimeEquals(ba, bb);
        }

        private static Task WriteJsonAsync(NetworkStream s, int status, string json, CancellationToken ct) =>
            WriteResponseAsync(s, status, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(json), ct);

        private static async Task WriteResponseAsync(NetworkStream s, int status, string contentType, byte[] body, CancellationToken ct)
        {
            string statusText = status switch { 200 => "OK", 400 => "Bad Request", 401 => "Unauthorized", 403 => "Forbidden", _ => "Not Found" };
            string head = string.Create(CultureInfo.InvariantCulture,
                $"HTTP/1.1 {status} {statusText}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
            byte[] hb = Encoding.ASCII.GetBytes(head);
            await s.WriteAsync(hb, ct);
            await s.WriteAsync(body, ct);
        }

        private static string HtmlPage() => """
<!DOCTYPE html>
<html lang="he" dir="rtl">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1,viewport-fit=cover">
<meta name="apple-mobile-web-app-capable" content="yes">
<meta name="theme-color" content="#0B0F17">
<title>PulseWatch Remote</title>
<style>
:root{--bg:#0B0F17;--card:#121826;--line:#1E293B;--txt:#F1F5F9;--mut:#94A3B8;--cpu:#38BDF8;--gpu:#34D399;--warn:#FBBF24;--hot:#F87171}
*{box-sizing:border-box;margin:0;padding:0;-webkit-tap-highlight-color:transparent}
body{background:var(--bg);color:var(--txt);font-family:system-ui,-apple-system,'Segoe UI',sans-serif;padding:14px;max-width:760px;margin:0 auto}
.top{display:flex;justify-content:space-between;align-items:center;gap:10px;margin-bottom:12px}
.brand{font-weight:700;font-size:18px;display:flex;align-items:center;gap:8px}
.dot{width:9px;height:9px;border-radius:50%;background:var(--gpu);box-shadow:0 0 8px var(--gpu)}
.dot.off{background:var(--hot);box-shadow:none}
.sub{font-size:12px;color:var(--mut)}
.banner{display:none;background:rgba(248,113,113,.15);border:1px solid var(--hot);color:#FECACA;padding:10px 12px;border-radius:12px;margin-bottom:12px;font-size:13px}
.bar{display:flex;flex-wrap:wrap;gap:6px;margin-bottom:12px}
button{background:var(--card);color:var(--txt);border:1px solid var(--line);border-radius:10px;padding:8px 12px;font-size:13px;font-weight:600;cursor:pointer}
button.active{background:rgba(56,189,248,.18);border-color:var(--cpu);color:var(--cpu)}
button:disabled{opacity:.4;cursor:default}
.grid{display:grid;grid-template-columns:repeat(2,1fr);gap:10px;margin-bottom:12px}
@media(max-width:480px){.grid{grid-template-columns:1fr}}
.card{background:var(--card);border:1px solid var(--line);border-radius:14px;padding:13px}
.h{font-size:12px;color:var(--mut);display:flex;justify-content:space-between;margin-bottom:6px}
.big{font-size:30px;font-weight:700;font-variant-numeric:tabular-nums;direction:ltr;display:inline-block}
.row{display:flex;justify-content:space-between;font-size:13px;padding:4px 0;border-top:1px solid rgba(255,255,255,.04)}
.val{font-variant-numeric:tabular-nums;direction:ltr;font-weight:600}
canvas{width:100%;height:130px;display:block}
.pinbox{display:none;background:var(--card);border:1px solid var(--line);border-radius:14px;padding:18px;text-align:center;margin:24px 0}
input{background:#0B0F17;color:var(--txt);border:1px solid var(--line);border-radius:8px;padding:8px 12px;font-size:16px;width:150px;text-align:center;direction:ltr;margin:0 6px}
</style>
</head>
<body>
<div class="top">
  <div>
    <div class="brand"><span id="dot" class="dot"></span><span>⚡ PulseWatch</span></div>
    <div id="host" class="sub">—</div>
  </div>
  <button id="osdBtn" onclick="post('/api/osd')">OSD</button>
</div>
<div id="emg" class="banner"></div>
<div id="pinBox" class="pinbox">
  <div id="pinLbl" style="margin-bottom:10px">הזן קוד גישה (PIN)</div>
  <input id="pinIn" type="password" inputmode="numeric" placeholder="PIN">
  <button onclick="savePin()">אישור</button>
</div>
<div id="app">
  <div id="profs" class="bar"></div>
  <div id="ocs" class="bar"></div>
  <div class="grid">
    <div class="card">
      <div class="h"><span>CPU</span><span id="cpuLoad">—</span></div>
      <div style="margin-bottom:8px"><span id="cpuTemp" class="big" style="color:var(--cpu)">—</span></div>
      <div class="row"><span data-he="הספק" data-en="Power">הספק</span><span id="cpuPow" class="val">—</span></div>
      <div class="row"><span data-he="תדר" data-en="Clock">תדר</span><span id="cpuClk" class="val">—</span></div>
      <div class="row"><span>CCD</span><span id="cpuCcd" class="val">—</span></div>
    </div>
    <div class="card">
      <div class="h"><span id="gpuTitle">GPU</span><span id="gpuLoad">—</span></div>
      <div style="margin-bottom:8px"><span id="gpuTemp" class="big" style="color:var(--gpu)">—</span></div>
      <div class="row"><span>Hot Spot / VRAM</span><span id="gpuHot" class="val">—</span></div>
      <div class="row"><span data-he="הספק / תדר" data-en="Power / Clock">הספק / תדר</span><span id="gpuPow" class="val">—</span></div>
      <div class="row"><span>VRAM</span><span id="gpuMem" class="val">—</span></div>
    </div>
  </div>
  <div class="card" style="margin-bottom:12px">
    <div class="h"><span data-he="טמפרטורות (60 שנ׳)" data-en="Temperatures (60 s)">טמפרטורות (60 שנ׳)</span><span style="direction:ltr"><span style="color:var(--cpu)">● CPU</span> &nbsp;<span style="color:var(--gpu)">● GPU</span> &nbsp;<span style="color:var(--warn)">● HotSpot</span></span></div>
    <canvas id="chart" width="680" height="140"></canvas>
  </div>
  <div class="grid">
    <div class="card">
      <div class="h"><span data-he="קירור ומאווררים" data-en="Cooling & fans">קירור ומאווררים</span></div>
      <div id="fans"></div>
    </div>
    <div class="card">
      <div class="h"><span data-he="מערכת ומכשירים" data-en="System & devices">מערכת ומכשירים</span></div>
      <div id="sys"></div>
    </div>
  </div>
</div>
<script>
let pin = localStorage.getItem('pw_pin') || '';
const $ = id => document.getElementById(id);
const esc = s => String(s??'').replace(/[&<>"']/g, m => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[m]));
const f = (v, u='', d=0) => v == null ? '—' : Number(v).toFixed(d) + u;
function savePin(){ pin = $('pinIn').value.trim(); localStorage.setItem('pw_pin', pin); tick(); }
async function post(url){
  await fetch(url, {method:'POST', headers:{'X-PulseWatch-Pin':pin}});
  setTimeout(tick, 180);
}
function setLang(code){
  const en = code === 'en';
  document.documentElement.lang = en ? 'en' : 'he';
  document.documentElement.dir = en ? 'ltr' : 'rtl';
  document.querySelectorAll('[data-he]').forEach(el => el.textContent = en ? el.dataset.en : el.dataset.he);
  $('pinLbl').textContent = en ? 'Enter access PIN' : 'הזן קוד גישה (PIN)';
}
function drawChart(h){
  const c = $('chart'), ctx = c.getContext('2d'), w = c.width, ht = c.height;
  ctx.clearRect(0,0,w,ht);
  const all = [...(h.cpu||[]), ...(h.gpu||[]), ...(h.hot||[])].filter(v => v > 0);
  if(!all.length) return;
  const min = Math.floor(Math.min(...all)/5)*5 - 5, max = Math.ceil(Math.max(...all)/5)*5 + 5, span = Math.max(15, max - min);
  ctx.strokeStyle = 'rgba(255,255,255,0.06)'; ctx.lineWidth = 1;
  for(let i=0;i<=3;i++){ const y = 10 + (ht-20)*(i/3); ctx.beginPath(); ctx.moveTo(32,y); ctx.lineTo(w-4,y); ctx.stroke(); ctx.fillStyle='#64748B'; ctx.font='11px system-ui'; ctx.fillText(Math.round(max - span*(i/3))+'°', 2, y+4); }
  const line = (arr, col) => {
    if(!arr || !arr.length) return;
    ctx.strokeStyle = col; ctx.lineWidth = 2; ctx.beginPath();
    let started = false;
    arr.forEach((v, i) => {
      if(v <= 0) return;
      const x = 34 + (w-40)*(i/Math.max(1,arr.length-1)), y = 10 + (ht-20)*(1 - (v - min)/span);
      if(!started){ ctx.moveTo(x,y); started = true; } else ctx.lineTo(x,y);
    });
    ctx.stroke();
  };
  line(h.cpu, '#38BDF8'); line(h.gpu, '#34D399'); line(h.hot, '#FBBF24');
}
async function tick(){
  try{
    const r = await fetch('/api/live', {headers:{'X-PulseWatch-Pin':pin}});
    if(r.status === 401){ $('pinBox').style.display='block'; $('app').style.display='none'; return; }
    $('pinBox').style.display='none'; $('app').style.display='block';
    const d = await r.json();
    $('dot').className = 'dot';
    setLang(d.lang);
    const en = d.lang === 'en';
    $('host').textContent = d.host + (d.board ? ' · ' + d.board : '');
    $('emg').style.display = d.emergency ? 'block' : 'none';
    $('emg').textContent = d.emergencyText || '';
    $('osdBtn').className = d.osd ? 'active' : '';
    $('osdBtn').disabled = !d.allowControl;

    $('profs').innerHTML = (d.profiles||[]).map(p => `<button class="${p.id===d.activeProfile?'active':''}" ${d.allowControl?'':'disabled'} onclick="post('/api/profile?id=${encodeURIComponent(p.id)}')">${esc(p.name)}</button>`).join('');
    $('ocs').innerHTML = (d.ocSlots||[]).map((has, i) => has ? `<button ${d.allowControl?'':'disabled'} onclick="post('/api/gpuslot?slot=${i+1}')">OC ${i+1}</button>` : '').join('');

    $('cpuTemp').textContent = f(d.cpu.temp, '°C');
    $('cpuLoad').textContent = f(d.cpu.load, '%');
    $('cpuPow').textContent = f(d.cpu.power, ' W');
    $('cpuClk').textContent = d.cpu.clock ? (d.cpu.clock/1000).toFixed(2)+' GHz' : '—';
    $('cpuCcd').textContent = f(d.cpu.ccd, '°C');

    $('gpuTitle').textContent = (d.gpuName || 'GPU').replace('NVIDIA GeForce ','');
    $('gpuTemp').textContent = f(d.gpu.temp, '°C');
    $('gpuLoad').textContent = f(d.gpu.load, '%');
    $('gpuHot').textContent = `${f(d.gpu.hotspot,'°')} / ${f(d.gpu.vramTemp,'°')}`;
    $('gpuPow').textContent = `${f(d.gpu.power,' W')} · ${f(d.gpu.clock,' MHz')}`;
    $('gpuMem').textContent = d.gpu.vramMb != null ? (d.gpu.vramMb/1024).toFixed(1)+' GB' : '—';

    $('fans').innerHTML = (d.fans||[]).map(c => `<div class="row"><span>${esc(c.name)}</span><span class="val">${c.rpm!=null?Math.round(c.rpm)+' RPM':'—'}${c.pct!=null?' · '+Math.round(c.pct)+'%':(c.auto?' · Auto':'')}</span></div>`).join('');

    const sRows = [
      [en?'Motherboard':'לוח אם', f(d.sys.mbTemp,'°C')],
      ['NVMe', f(d.sys.nvmeTemp,'°C')],
      ['RAM', d.sys.ramUsed!=null ? `${d.sys.ramUsed.toFixed(1)} GB (${f(d.sys.ramLoad,'%')})` : '—'],
      [en?'Network':'רשת', `↓ ${f(d.sys.netDown,' MB/s',1)} · ↑ ${f(d.sys.netUp,' MB/s',1)}`]
    ];
    if(d.sys.batLevel != null) sRows.push([en?'Battery / UPS':'סוללה / אל-פסק', `${f(d.sys.batLevel,'%')}${d.sys.batPower!=null?' · '+f(d.sys.batPower,' W',1):''}`]);
    (d.peripherals||[]).forEach(p => sRows.push(['🔋 ' + p.name, p.pct + '%']));
    $('sys').innerHTML = sRows.map(([k,v]) => `<div class="row"><span>${esc(k)}</span><span class="val">${esc(v)}</span></div>`).join('');
    drawChart(d.history || {});
  }catch{ $('dot').className = 'dot off'; }
}
tick(); setInterval(tick, 1000);
</script>
</body>
</html>
""";
    }
}

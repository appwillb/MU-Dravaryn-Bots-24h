using System.Buffers;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using MUnique.OpenMU.Network;
using MUnique.OpenMU.Network.Packets;
using MUnique.OpenMU.Network.Packets.ClientToServer;
using MUnique.OpenMU.Network.Packets.ServerToClient;
using MUnique.OpenMU.Network.SimpleModulus;
using MUnique.OpenMU.Network.Xor;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

var dataDir = Environment.GetEnvironmentVariable("BOTS_DATA_DIR") ?? "/app/data";
Directory.CreateDirectory(dataDir);
var configPath = Path.Combine(dataDir, "bots_config.json");
var adminPass = Environment.GetEnvironmentVariable("BOTS_ADMIN_PASS") ?? "DravarynBots2026!";

var manager = new BotManager(configPath);
manager.LoadConfig();
manager.StartEnabledBots();

// Simple cookie/header auth for Web Admin Panel
bool IsAuthed(HttpContext ctx) =>
    ctx.Request.Cookies.TryGetValue("drv_bots_auth", out var tok) && tok == Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(adminPass)));

app.MapGet("/", (HttpContext ctx) =>
{
    if (!IsAuthed(ctx))
    {
        return Results.Content(HtmlTemplates.LoginPage(ctx.Request.Query.ContainsKey("err")), "text/html; charset=utf-8");
    }
    return Results.Content(HtmlTemplates.DashboardPage(manager), "text/html; charset=utf-8");
});

app.MapPost("/login", async (HttpContext ctx) =>
{
    var form = await ctx.Request.ReadFormAsync();
    if (form["password"] == adminPass)
    {
        ctx.Response.Cookies.Append("drv_bots_auth", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(adminPass))),
            new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Lax });
        return Results.Redirect("/");
    }
    return Results.Redirect("/?err=1");
});

app.MapPost("/api/save", async (HttpContext ctx) =>
{
    if (!IsAuthed(ctx)) return Results.Unauthorized();
    try
    {
        var body = await JsonSerializer.DeserializeAsync<GlobalConfig>(ctx.Request.Body, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (body == null) return Results.BadRequest("JSON invalido");
        manager.UpdateConfig(body);
        return Results.Ok(new { ok = true });
    }
    catch (Exception ex)
    {
        manager.Log("Erro /api/save: " + ex.Message);
        return Results.Problem(ex.Message);
    }
});

app.MapPost("/api/start-all", (HttpContext ctx) =>
{
    if (!IsAuthed(ctx)) return Results.Unauthorized();
    manager.StartEnabledBots();
    return Results.Ok(new { ok = true });
});

app.MapPost("/api/stop-all", (HttpContext ctx) =>
{
    if (!IsAuthed(ctx)) return Results.Unauthorized();
    manager.StopAll();
    return Results.Ok(new { ok = true });
});

app.MapPost("/api/apply-stats/{name}", (HttpContext ctx, string name) =>
{
    if (!IsAuthed(ctx)) return Results.Unauthorized();
    var ok = manager.ApplyStats(name);
    return Results.Ok(new { ok });
});

app.MapGet("/api/status", (HttpContext ctx) =>
{
    if (!IsAuthed(ctx)) return Results.Unauthorized();
    return Results.Ok(new
    {
        bots = manager.GetStatuses(),
        logs = manager.Logs.Reverse().Take(80).Reverse().ToArray()
    });
});

app.Run();

public class BotConfig
{
    public string Name { get; set; } = "";
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
    public string Character { get; set; } = "";
    public string HomeMap { get; set; } = "Lorencia";
    public string UpMap { get; set; } = "Arena";
    public int Str { get; set; } = 1000;
    public int Agi { get; set; } = 1000;
    public int Vit { get; set; } = 500;
    public int Ene { get; set; } = 1000;
    public int Cmd { get; set; } = 500;
    public string SetPreset { get; set; } = "Dark Master +15 / Solei Scepter / Cape +15";
    public bool Enabled { get; set; } = true;
}

public class GlobalConfig
{
    public string ServerIp { get; set; } = "187.127.26.213";
    public int GamePort { get; set; } = 45902;
    public string ClientVersion { get; set; } = "2274:";
    public string ClientSerial { get; set; } = "TbYehR2hFUPBKgZj";
    public string GeminiApiKey { get; set; } = "";
    public int MaxNoviceLevel { get; set; } = 250;
    public ushort SummonSkillId { get; set; } = 63;
    public ushort AttackSkillId { get; set; } = 61;
    public List<BotConfig> Bots { get; set; } = new();
}

public class BotManager
{
    private readonly string _configPath;
    public GlobalConfig Config { get; private set; } = new();
    private readonly ConcurrentDictionary<string, BotRunner> _runners = new();
    public ConcurrentQueue<string> Logs { get; } = new();

    public BotManager(string configPath) => _configPath = configPath;

    public void Log(string msg)
    {
        Logs.Enqueue($"[{DateTime.Now:HH:mm:ss}] {msg}");
        while (Logs.Count > 200) Logs.TryDequeue(out _);
    }

    public void LoadConfig()
    {
        if (File.Exists(_configPath))
        {
            Config = JsonSerializer.Deserialize<GlobalConfig>(File.ReadAllText(_configPath)) ?? new GlobalConfig();
            if (Config.Bots.Count > 0 && Config.Bots.All(b => string.IsNullOrWhiteSpace(b.Username)))
            {
                for (int i = 0; i < Config.Bots.Count && i < 8; i++)
                {
                    Config.Bots[i].Username = $"guiadl{i + 1}";
                    Config.Bots[i].Password = "DravarynBot@2026";
                    Config.Bots[i].Character = i < 5 ? $"GuiaLor{i + 1}" : $"GuiaNor{i - 4}";
                }
                SaveConfig();
            }
            return;
        }
        Config = new GlobalConfig
        {
            Bots = new List<BotConfig>
            {
                new() { Name = "Guia_Lorencia1", Username = "guiadl1", Password = "DravarynBot@2026", Character = "GuiaLor1", HomeMap = "Lorencia", UpMap = "Arena" },
                new() { Name = "Guia_Lorencia2", Username = "guiadl2", Password = "DravarynBot@2026", Character = "GuiaLor2", HomeMap = "Lorencia", UpMap = "Arena" },
                new() { Name = "Guia_Lorencia3", Username = "guiadl3", Password = "DravarynBot@2026", Character = "GuiaLor3", HomeMap = "Lorencia", UpMap = "LostTower" },
                new() { Name = "Guia_Lorencia4", Username = "guiadl4", Password = "DravarynBot@2026", Character = "GuiaLor4", HomeMap = "Lorencia", UpMap = "Tarkan" },
                new() { Name = "Guia_Lorencia5", Username = "guiadl5", Password = "DravarynBot@2026", Character = "GuiaLor5", HomeMap = "Lorencia", UpMap = "Arena" },
                new() { Name = "Guia_Noria1", Username = "guiadl6", Password = "DravarynBot@2026", Character = "GuiaNor1", HomeMap = "Noria", UpMap = "Arena" },
                new() { Name = "Guia_Noria2", Username = "guiadl7", Password = "DravarynBot@2026", Character = "GuiaNor2", HomeMap = "Noria", UpMap = "LostTower" },
                new() { Name = "Guia_Noria3", Username = "guiadl8", Password = "DravarynBot@2026", Character = "GuiaNor3", HomeMap = "Noria", UpMap = "Tarkan" }
            }
        };
        SaveConfig();
    }

    public void SaveConfig() =>
        File.WriteAllText(_configPath, JsonSerializer.Serialize(Config, new JsonSerializerOptions { WriteIndented = true }));

    public void UpdateConfig(GlobalConfig next)
    {
        StopAll();
        Config = next;
        SaveConfig();
        StartEnabledBots();
    }

    public void StartEnabledBots()
    {
        foreach (var b in Config.Bots.Where(x => x.Enabled && !string.IsNullOrWhiteSpace(x.Username)))
        {
            var r = _runners.GetOrAdd(b.Name, _ => new BotRunner(b, Config, Log));
            r.UpdateConfig(b, Config);
            r.Start();
        }
    }

    public void StopAll()
    {
        foreach (var r in _runners.Values) r.Stop();
    }

    public bool ApplyStats(string name) => _runners.TryGetValue(name, out var r) && r.ApplyConfiguredStats();

    public object[] GetStatuses() => Config.Bots.Select(b => new
    {
        name = b.Name,
        status = _runners.TryGetValue(b.Name, out var r) ? r.Status : "Offline"
    }).ToArray();
}

public class BotRunner
{
    private BotConfig _cfg;
    private GlobalConfig _global;
    private readonly Action<string> _log;
    private CancellationTokenSource? _cts;
    private Connection? _conn;
    public string Status { get; private set; } = "Offline";

    private readonly ConcurrentDictionary<ushort, string> _players = new();
    private readonly ConcurrentDictionary<ushort, byte> _monsters = new();
    private readonly ConcurrentDictionary<ushort, DateTime> _invited = new();
    private readonly ConcurrentDictionary<string, DateTime> _replied = new();
    private bool _inUpMap;
    private DateTime _partyAt = DateTime.MinValue;
    private byte _curX = 140, _curY = 125;
    private DateTime _lastIdleWalk = DateTime.MinValue;

    public BotRunner(BotConfig cfg, GlobalConfig global, Action<string> log)
    {
        _cfg = cfg;
        _global = global;
        _log = log;
    }

    public void UpdateConfig(BotConfig cfg, GlobalConfig global)
    {
        _cfg = cfg;
        _global = global;
    }

    public void Start()
    {
        if (_cts != null) return;
        _cts = new CancellationTokenSource();
        _ = RunLoopAsync(_cts.Token);
    }

    public void Stop()
    {
        _cts?.Cancel();
        _cts = null;
        _conn?.DisconnectAsync();
        _conn = null;
        Status = "Offline";
    }

    public bool ApplyConfiguredStats()
    {
        if (_conn == null || Status == "Offline") return false;
        _ = Task.Run(async () =>
        {
            await SendChat($"/addstr {_cfg.Str}"); await Task.Delay(300);
            await SendChat($"/addagi {_cfg.Agi}"); await Task.Delay(300);
            await SendChat($"/addvit {_cfg.Vit}"); await Task.Delay(300);
            await SendChat($"/addene {_cfg.Ene}"); await Task.Delay(300);
            await SendChat($"/addcmd {_cfg.Cmd}");
            _log($"[{_cfg.Name}] Pontos aplicados: STR={_cfg.Str} AGI={_cfg.Agi} VIT={_cfg.Vit} ENE={_cfg.Ene} CMD={_cfg.Cmd}");
        });
        return true;
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                Status = "Conectando...";
                _log($"[{_cfg.Name}] Conectando em {_global.ServerIp}:{_global.GamePort}...");
                using var tcp = new TcpClient();
                using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connCts.CancelAfter(5000);
                await tcp.ConnectAsync(_global.ServerIp, _global.GamePort, connCts.Token);
                _log($"[{_cfg.Name}] TCP conectado! Aguardando Welcome...");
                var pipe = Pipelines.Sockets.Unofficial.SocketConnection.Create(tcp.Client);
                var encryptor = new PipelinedXor32Encryptor(new PipelinedSimpleModulusEncryptor(pipe.Output, PipelinedSimpleModulusEncryptor.DefaultClientKey).Writer);
                var decryptor = new PipelinedSimpleModulusDecryptor(pipe.Input, PipelinedSimpleModulusDecryptor.DefaultClientKey);
                _conn = new Connection(pipe, decryptor, encryptor, NullLogger<Connection>.Instance);
                _conn.PacketReceived += OnPacketAsync;
                _ = _conn.BeginReceiveAsync();

                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1.5));
                var lastPing = DateTime.UtcNow;
                while (!ct.IsCancellationRequested && _conn.Connected)
                {
                    await timer.WaitForNextTickAsync(ct);
                    if ((DateTime.UtcNow - lastPing).TotalSeconds >= 10)
                    {
                        lastPing = DateTime.UtcNow;
                        await _conn.SendPingAsync((uint)Environment.TickCount, 50);
                    }
                    await AiTickAsync();
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _log($"[{_cfg.Name}] Erro/Reconectando: {ex.Message}");
                Status = "Reconectando...";
                await Task.Delay(5000, ct);
            }
        }
        Status = "Offline";
    }

    private async ValueTask OnPacketAsync(ReadOnlySequence<byte> seq)
    {
        var pkt = seq.ToArray();
        if (pkt.Length < 3) return;
        int hdr = (pkt[0] == 0xC1 || pkt[0] == 0xC3) ? 2 : 3;
        if (pkt.Length <= hdr) return;
        byte code = pkt[hdr];
        byte sub = pkt.Length > hdr + 1 ? pkt[hdr + 1] : (byte)0;

        if (code == 0xF1 && sub == 0x00 && _conn != null)
        {
            await _conn.SendLoginLongPasswordAsync(
                Xor3(_cfg.Username, 10),
                Xor3(_cfg.Password, 20),
                (uint)Environment.TickCount,
                Encoding.ASCII.GetBytes(_global.ClientVersion.PadRight(5, '\0')[..5]),
                Encoding.ASCII.GetBytes(_global.ClientSerial.PadRight(16, '\0')[..16]));
        }
        else if (code == 0xF1 && sub == 0x01 && pkt.Length > hdr + 2 && pkt[hdr + 2] == 1 && _conn != null)
        {
            await _conn.SendRequestCharacterListAsync(0);
        }
        else if (code == 0xF3 && sub == 0x00 && _conn != null)
        {
            var listAscii = Encoding.ASCII.GetString(pkt);
            if (!listAscii.Contains(_cfg.Character, StringComparison.OrdinalIgnoreCase))
            {
                _log($"[{_cfg.Name}] Criando Dark Lord {_cfg.Character} no servidor...");
                await _conn.SendCreateCharacterAsync(_cfg.Character, CharacterClassNumber.DarkLord);
            }
            else
            {
                await _conn.SendSelectCharacterAsync(_cfg.Character);
            }
        }
        else if (code == 0xF3 && sub == 0x01 && _conn != null)
        {
            _log($"[{_cfg.Name}] Personagem {_cfg.Character} criado! Entrando no jogo...");
            await Task.Delay(300);
            await _conn.SendSelectCharacterAsync(_cfg.Character);
        }
        else if (code == 0xF3 && sub == 0x03)
        {
            if (pkt.Length > hdr + 3) { _curX = pkt[hdr + 2]; _curY = pkt[hdr + 3]; }
            Status = $"Online ({_cfg.HomeMap})";
            _log($"[{_cfg.Name}] Logado como {_cfg.Character} em ({_curX},{_curY})! Indo para {_cfg.HomeMap}.");
            await SendChat($"/move {_cfg.HomeMap}");
        }
        else if (code == 0x00 || code == 0x02)
        {
            await HandleChatAsync(pkt, hdr, code == 0x02);
        }
        else if (code == 0x12 && pkt.Length > hdr + 1)
        {
            ParsePlayersScope(pkt, hdr);
        }
        else if (code == 0x13 && pkt.Length > hdr + 1)
        {
            try
            {
                var mobs = new AddNpcsToScopeRef(pkt);
                for (int i = 0; i < mobs.NpcCount; i++)
                {
                    _monsters[mobs[i].Id] = 1;
                }
            }
            catch { }
        }
        else if (code == 0x14 && pkt.Length > hdr + 1)
        {
            int count = pkt[hdr + 1], off = hdr + 2;
            for (int i = 0; i < count && off + i * 2 + 2 <= pkt.Length; i++)
            {
                ushort id = (ushort)(((pkt[off + i * 2] & 0x7F) << 8) | pkt[off + i * 2 + 1]);
                _players.TryRemove(id, out _);
                _monsters.TryRemove(id, out _);
            }
        }
        else if (code == 0x42 && pkt.Length > hdr + 2)
        {
            bool ok = pkt[hdr + 1] == 1;
            int count = pkt[hdr + 2];
            if (ok && count >= 2 && !_inUpMap && _conn != null)
            {
                _inUpMap = true;
                _partyAt = DateTime.UtcNow;
                Status = $"Upando ({_cfg.HomeMap} -> {_cfg.UpMap})";
                _log($"[{_cfg.Name}] Party aceita! Saindo do portao de {_cfg.HomeMap} para upar novato Lv1+, depois {_cfg.UpMap}.");
                _ = Task.Run(async () =>
                {
                    await SendChat($"Party aceita! Me siga para fora da cidade, depois vamos {_cfg.UpMap}!");
                    await Task.Delay(500);
                    // Walk outside SafeZone to kill monsters for Lv 1-50 novices
                    if (_cfg.HomeMap.Equals("Noria", StringComparison.OrdinalIgnoreCase))
                        await WalkToAsync(176, 72);
                    else
                        await WalkToAsync(138, 92);

                    // Attack mobs outside town for 40s so Lv 1 reaches Lv 50+ at 1000x XP
                    for (int t = 0; t < 25 && _inUpMap && _conn != null; t++)
                    {
                        var mob = _monsters.Keys.FirstOrDefault();
                        if (mob != 0) await _conn.SendTargetedSkillAsync(_global.AttackSkillId, mob);
                        await Task.Delay(1500);
                    }
                    if (!_inUpMap || _conn == null) return;

                    Status = $"Upando ({_cfg.UpMap})";
                    await SendChat($"Indo para {_cfg.UpMap} e puxando com Summon!");
                    await Task.Delay(400);
                    await SendChat($"/move {_cfg.UpMap}");
                    await Task.Delay(2500);
                    foreach (var pid in _players.Keys)
                    {
                        if (_conn != null) await _conn.SendTargetedSkillAsync(_global.SummonSkillId, pid);
                        await Task.Delay(250);
                    }
                });
            }
            else if ((!ok || count < 2) && _inUpMap)
            {
                _inUpMap = false;
                Status = $"Online ({_cfg.HomeMap})";
                await SendChat($"/move {_cfg.HomeMap}");
            }
        }
    }

    private async Task WalkToAsync(byte targetX, byte targetY)
    {
        if (_conn == null) return;
        for (int stepBatch = 0; stepBatch < 10 && (_curX != targetX || _curY != targetY); stepBatch++)
        {
            var dirs = new List<byte>();
            byte sx = _curX, sy = _curY;
            for (int s = 0; s < 8 && (_curX != targetX || _curY != targetY); s++)
            {
                int dx = Math.Sign(targetX - _curX);
                int dy = Math.Sign(targetY - _curY);
                byte dir = (dx, dy) switch
                {
                    (0, -1) => 0, (1, -1) => 1, (1, 0) => 2, (1, 1) => 3,
                    (0, 1) => 4, (-1, 1) => 5, (-1, 0) => 6, (-1, -1) => 7,
                    _ => 0
                };
                dirs.Add(dir);
                _curX = (byte)(_curX + dx);
                _curY = (byte)(_curY + dy);
            }
            if (dirs.Count == 0) break;
            // Pack 4-bit directions into bytes (2 steps per byte)
            int packedLen = (dirs.Count + 1) / 2;
            var packed = new byte[packedLen];
            for (int i = 0; i < dirs.Count; i++)
            {
                if (i % 2 == 0) packed[i / 2] |= (byte)(dirs[i] << 4);
                else packed[i / 2] |= dirs[i];
            }
            await _conn.SendWalkRequestAsync(sx, sy, (byte)dirs.Count, dirs[^1], packed);
            await Task.Delay(dirs.Count * 280);
        }
    }

    private async Task AiTickAsync()
    {
        if (_conn == null || (!Status.StartsWith("Online") && !Status.StartsWith("Upando"))) return;
        if (!_inUpMap)
        {
            if ((DateTime.UtcNow - _lastIdleWalk).TotalSeconds > 20)
            {
                _lastIdleWalk = DateTime.UtcNow;
                byte baseX = (byte)(_cfg.HomeMap.Equals("Noria", StringComparison.OrdinalIgnoreCase) ? 176 : 140);
                byte baseY = (byte)(_cfg.HomeMap.Equals("Noria", StringComparison.OrdinalIgnoreCase) ? 102 : 124);
                byte nx = (byte)(baseX + Random.Shared.Next(-3, 4));
                byte ny = (byte)(baseY + Random.Shared.Next(-3, 4));
                await WalkToAsync(nx, ny);
            }
            foreach (var kv in _players)
            {
                if (!_invited.TryGetValue(kv.Key, out var last) || (DateTime.UtcNow - last).TotalSeconds > 60)
                {
                    _invited[kv.Key] = DateTime.UtcNow;
                    await _conn.SendPartyInviteRequestAsync(kv.Key);
                    break;
                }
            }
        }
        else
        {
            var mob = _monsters.Keys.FirstOrDefault();
            if (mob != 0) await _conn.SendTargetedSkillAsync(_global.AttackSkillId, mob);
            if ((DateTime.UtcNow - _partyAt).TotalMinutes > 10)
            {
                _inUpMap = false;
                Status = $"Online ({_cfg.HomeMap})";
                await SendChat($"/move {_cfg.HomeMap}");
            }
        }
    }

    private bool _loggedScopeHex = false;

    private static bool IsValidCharName(string s) =>
        !string.IsNullOrEmpty(s) && s.Length >= 3 && s.Length <= 10 && s.All(c => char.IsLetterOrDigit(c));

    private void ParsePlayersScope(byte[] pkt, int hdr)
    {
        // Extended 0x12 (AddCharacterToScope): C2 lenH lenL 12 KeyL KeyH(4..5) ... Name(16..25)
        if (pkt.Length >= 26 && hdr == 3)
        {
            ushort id = (ushort)(pkt[4] | ((pkt[5] & 0x7F) << 8));
            string name = Encoding.ASCII.GetString(pkt, 16, 10).Split('\0')[0].Trim();
            if (IsValidCharName(name))
            {
                if (!IsBotName(name))
                {
                    _players[id] = name;
                    _log($"[{_cfg.Name}] Jogador perto: {name} (ID {id})");
                }
                return;
            }
        }
    }

    private bool IsBotName(string name) =>
        _global.Bots.Any(b => !string.IsNullOrWhiteSpace(b.Character) && b.Character.Equals(name, StringComparison.OrdinalIgnoreCase));

    private async Task HandleChatAsync(byte[] pkt, int hdr, bool isWhisper)
    {
        if (pkt.Length <= hdr + 12 || _conn == null) return;
        string sender = Encoding.ASCII.GetString(pkt, hdr + 1, 10).Split('\0')[0].Trim();
        if (string.IsNullOrEmpty(sender) || IsBotName(sender)) return;
        string msg = Encoding.UTF8.GetString(pkt, hdr + 11, pkt.Length - (hdr + 11)).Split('\0')[0].Trim();
        if (string.IsNullOrEmpty(msg)) return;
        string q = msg.ToLowerInvariant();
        _log($"[{_cfg.Name}] Chat de {sender}: {msg}");

        if (q.Contains("party") || q.Contains("upar") || q.Contains("pt"))
        {
            var target = _players.FirstOrDefault(x => x.Value.Equals(sender, StringComparison.OrdinalIgnoreCase)).Key;
            if (target != 0)
            {
                await _conn.SendPartyInviteRequestAsync(target);
                _log($"[{_cfg.Name}] Convite de Party enviado para {sender} (ID {target})");
            }
            else
            {
                _log($"[{_cfg.Name}] {sender} pediu party, mas nao esta em _players (total={_players.Count})");
            }
        }

        if (msg.Contains('?') || q.Contains("oi") || q.Contains("ola") || q.Contains("olá") || q.Contains("bom dia") || q.Contains("boa tarde") || q.Contains("boa noite") || q.Contains("eae") || q.Contains("salve") || q.Contains("ajuda") || q.Contains("como") || q.Contains("onde") || q.Contains("reset") || q.Contains("vip") || q.Contains("comando") || isWhisper)
        {
            if (_replied.TryGetValue(sender, out var last) && (DateTime.UtcNow - last).TotalSeconds < 5) return;
            _replied[sender] = DateTime.UtcNow;
            string reply = await AnswerAsync(sender, msg);
            if (reply.Length > 85) reply = reply[..82] + "...";
            if (isWhisper) await _conn.SendWhisperMessageAsync(sender, reply);
            else await SendChat(reply);
            _log($"[{_cfg.Name}] Respondeu {sender}: {reply}");
        }
    }

    private async Task<string> AnswerAsync(string sender, string q)
    {
        string l = q.ToLowerInvariant();
        if (l == "oi" || l == "ola" || l == "olá" || l.Contains("bom dia") || l.Contains("boa tarde") || l.Contains("boa noite") || l.Contains("eae") || l.Contains("salve"))
            return $"Ola {sender}! Sou Guia Dravaryn. Diga 'party' que te upo, ou pergunte algo!";
        if (l.Contains("reset")) return $"{sender}: Use /reset (ou /resetinfo para ver os requisitos)!";
        if (l.Contains("add") || l.Contains("ponto")) return $"{sender}: Use /addstr /addagi /addvit /addene /addcmd + valor!";
        if (l.Contains("vip")) return $"{sender}: MU Dravaryn eh 100% gratis e sem VIP!";
        if (l.Contains("arena") || l.Contains("spot") || l.Contains("upar")) return $"{sender}: Arena tem 27 spots abertos! Diga 'party' que te puxo!";
        if (l.Contains("off")) return $"{sender}: Use /offlevel para upar offline!";
        if (l.Contains("pk")) return $"{sender}: Use /pkclear para limpar PK!";
        if (l.Contains("site")) return $"{sender}: https://mudravaryn.com.br/";

        if (!string.IsNullOrWhiteSpace(_global.GeminiApiKey))
        {
            try
            {
                using var http = new HttpClient();
                var url = $"https://generativelanguage.googleapis.com/v1beta/models/gemini-2.0-flash:generateContent?key={_global.GeminiApiKey}";
                var payload = JsonSerializer.Serialize(new
                {
                    contents = new[] { new { parts = new[] { new { text = $"Guia do MU Dravaryn (Season 6, 1000x, 100% gratis sem VIP, /reset /add* /offlevel /openware /pkclear, Arena 27 spots). Responda em portugues em max 80 caracteres para {sender}: {q}" } } } }
                });
                var resp = await http.PostAsync(url, new StringContent(payload, Encoding.UTF8, "application/json"));
                var json = await resp.Content.ReadAsStringAsync();
                var m = Regex.Match(json, "\"text\"\\s*:\\s*\"([^\"]+)\"");
                if (m.Success) return m.Groups[1].Value.Replace("\\n", " ").Trim();
            }
            catch { }
        }
        return $"{sender}: Comandos: /reset /addstr /offlevel /openware. Diga 'party'!";
    }

    private ValueTask SendChat(string text) =>
        _conn != null ? _conn.SendPublicChatMessageAsync(_cfg.Character, text) : ValueTask.CompletedTask;

    private static byte[] Xor3(string s, int len)
    {
        var buf = new byte[len];
        var raw = Encoding.ASCII.GetBytes(s ?? "");
        Array.Copy(raw, buf, Math.Min(raw.Length, len));
        byte[] k = { 0xFC, 0xCF, 0xAB };
        for (int i = 0; i < len; i++) buf[i] ^= k[i % 3];
        return buf;
    }
}

static class HtmlTemplates
{
    public static string LoginPage(bool err) => $@"<!DOCTYPE html><html><head><meta charset='utf-8'><title>Bots 24h - Login</title>
<style>body{{background:#0b0d14;color:#fff;font-family:Segoe UI;display:flex;justify-content:center;align-items:center;height:100vh;margin:0}}
.box{{background:#141826;padding:28px;border-radius:10px;border:1px solid #2b324d;width:320px}}h2{{color:#d4af37;margin-top:0}}
input,button{{width:100%;padding:10px;margin-top:10px;border-radius:6px;border:1px solid #353e5e;background:#0e111b;color:#fff;box-sizing:border-box}}
button{{background:#d4af37;color:#111;font-weight:bold;border:none;cursor:pointer}}</style></head>
<body><form class='box' method='post' action='/login'><h2>Bots Ajudantes 24h</h2>
{(err ? "<p style='color:#ff6b6b'>Senha incorreta.</p>" : "")}
<input type='password' name='password' placeholder='Senha Admin' required><button type='submit'>Entrar</button></form></body></html>";

    public static string DashboardPage(BotManager mgr)
    {
        var cfgJson = JsonSerializer.Serialize(mgr.Config);
        return $@"<!DOCTYPE html><html><head><meta charset='utf-8'><title>MU Dravaryn • Bots 24h</title>
<style>body{{background:#0b0d14;color:#e6ebf5;font-family:Segoe UI;margin:0;padding:20px}}
.card{{background:#141826;border:1px solid #2b324d;border-radius:10px;padding:18px;margin-bottom:16px}}
h1,h3{{color:#d4af37;margin-top:0}}table{{width:100%;border-collapse:collapse;font-size:13px}}
th,td{{padding:6px;border-bottom:1px solid #252b42}}input,select{{background:#0e111b;color:#fff;border:1px solid #353e5e;padding:5px;border-radius:4px;width:100%}}
button{{padding:8px 14px;border-radius:6px;border:none;cursor:pointer;font-weight:bold;margin-right:6px}}
.btn-g{{background:#228b54;color:#fff}}.btn-r{{background:#a8323e;color:#fff}}.btn-y{{background:#d4af37;color:#111}}
pre{{background:#0a0b12;color:#b4dcbe;padding:12px;border-radius:6px;height:200px;overflow:auto;font-size:12px}}</style></head>
<body><div class='card'><h1>⚡ MU Dravaryn • Painel dos Bots Ajudantes 24h (IA Grátis)</h1>
<button class='btn-g' onclick='api(""/api/start-all"")'>▶ Iniciar Bots</button>
<button class='btn-r' onclick='api(""/api/stop-all"")'>■ Parar Todos</button>
<button class='btn-y' onclick='saveAll()'>💾 Salvar e Aplicar</button>
<div style='margin-top:12px;display:grid;grid-template-columns:repeat(4,1fr);gap:10px'>
<label>Server Host/IP<input id='ServerIp'></label>
<label>GamePort<input id='GamePort' type='number'></label>
<label>Gemini Key (Grátis/Opcional)<input id='GeminiApiKey'></label>
<label>Skill Summon / Ataque<input id='Skills' readonly></label></div></div>
<div class='card'><h3>Bots (Lorencia x5 / Noria x3) — Editar Pontos, Mapas e Sets</h3>
<table><thead><tr><th>Nome</th><th>Login</th><th>Senha</th><th>Personagem DL</th><th>Cidade</th><th>Mapa Up</th><th>STR</th><th>AGI</th><th>VIT</th><th>ENE</th><th>CMD</th><th>Set (Guia GM)</th><th>Status / Ações</th></tr></thead>
<tbody id='tb'></tbody></table></div>
<div class='card'><h3>Logs ao Vivo</h3><pre id='logs'></pre></div>
<script>
let cfg = {cfgJson};
document.getElementById('ServerIp').value = cfg.ServerIp;
document.getElementById('GamePort').value = cfg.GamePort;
document.getElementById('GeminiApiKey').value = cfg.GeminiApiKey || '';
document.getElementById('Skills').value = cfg.SummonSkillId + ' / ' + cfg.AttackSkillId;

function render() {{
  const tb = document.getElementById('tb'); tb.innerHTML = '';
  cfg.Bots.forEach((b, i) => {{
    tb.innerHTML += `<tr>
      <td><input value='${{b.Name}}' onchange='cfg.Bots[${{i}}].Name=this.value'></td>
      <td><input value='${{b.Username}}' onchange='cfg.Bots[${{i}}].Username=this.value'></td>
      <td><input type='password' value='${{b.Password}}' onchange='cfg.Bots[${{i}}].Password=this.value'></td>
      <td><input value='${{b.Character}}' onchange='cfg.Bots[${{i}}].Character=this.value'></td>
      <td><input value='${{b.HomeMap}}' onchange='cfg.Bots[${{i}}].HomeMap=this.value'></td>
      <td><input value='${{b.UpMap}}' onchange='cfg.Bots[${{i}}].UpMap=this.value'></td>
      <td><input type='number' value='${{b.Str}}' onchange='cfg.Bots[${{i}}].Str=+this.value'></td>
      <td><input type='number' value='${{b.Agi}}' onchange='cfg.Bots[${{i}}].Agi=+this.value'></td>
      <td><input type='number' value='${{b.Vit}}' onchange='cfg.Bots[${{i}}].Vit=+this.value'></td>
      <td><input type='number' value='${{b.Ene}}' onchange='cfg.Bots[${{i}}].Ene=+this.value'></td>
      <td><input type='number' value='${{b.Cmd}}' onchange='cfg.Bots[${{i}}].Cmd=+this.value'></td>
      <td><input value='${{b.SetPreset}}' onchange='cfg.Bots[${{i}}].SetPreset=this.value'></td>
      <td><span id='st_${{b.Name}}'>...</span> <button class='btn-y' onclick='api(""/api/apply-stats/""+b.Name)'>Aplicar Pts</button></td>
    </tr>`;
  }});
}}
async function api(u) {{ await fetch(u, {{method:'POST'}}); refresh(); }}
async function saveAll() {{
  cfg.ServerIp = document.getElementById('ServerIp').value;
  cfg.GamePort = +document.getElementById('GamePort').value;
  cfg.GeminiApiKey = document.getElementById('GeminiApiKey').value;
  const r = await fetch('/api/save', {{method:'POST',headers:{{'Content-Type':'application/json'}},body:JSON.stringify(cfg)}});
  if (!r.ok) {{ alert('Erro ao salvar: ' + await r.text()); return; }}
  alert('Salvo e aplicado!'); refresh();
}}
async function refresh() {{
  const r = await fetch('/api/status'); if (!r.ok) return;
  const d = await r.json();
  d.bots.forEach(x => {{ const el = document.getElementById('st_'+x.name); if(el) el.textContent = x.status; }});
  document.getElementById('logs').textContent = d.logs.join('\n');
}}
render(); refresh(); setInterval(refresh, 3000);
</script></body></html>";
    }
}

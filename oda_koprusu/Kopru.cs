using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

class Packet
{
    public int Type;
    public byte[] Id = new byte[12];
    public Dictionary<int, byte[]> Attributes = new Dictionary<int, byte[]>();
}

class Waiter
{
    public ManualResetEvent Done = new ManualResetEvent(false);
    public string Answer;
}

static class Kopru
{
    const int GamePort = 7240;
    static readonly int[] Ports = { 7240, 7241, 7243, 7245, 7247, 7249, 7251, 7253, 7255 };
    static Process battleServer;
    const int LocalPort = 7241;
    const int ReportPort = 7300;
    const int Slots = 3;
    static volatile int busy = -1;
    static readonly Process[] pool = new Process[Slots];
    static readonly DateTime[] idle = new DateTime[Slots];
    static readonly DateTime[] launched = new DateTime[Slots];
    static DateTime opened;
    const int Rooms = 4;
    static readonly Process[] rooms = new Process[Rooms];
    static readonly int[] roomScene = new int[Rooms];
    static readonly DateTime[] roomUsed = new DateTime[Rooms];
    static readonly bool[] roomSeen = new bool[Rooms];
    static readonly object roomLock = new object();
    static readonly object Link = new object();
    static readonly Dictionary<int, Waiter> Waiting = new Dictionary<int, Waiter>();
    static ClientWebSocket channel;
    static string channelRoom;
    static volatile string room = "";
    static volatile string role = "";
    static Process server, game, battle;
    static volatile string player = "";
    static int sequence;
    static readonly byte[] Cookie = { 0x21, 0x12, 0xA4, 0x42 };
    static readonly byte[] Probe = Encoding.ASCII.GetBytes("KPNG");
    static readonly Dictionary<string, string> Settings = new Dictionary<string, string>();
    static readonly Dictionary<string, Socket> Locals = new Dictionary<string, Socket>();
    static readonly RandomNumberGenerator Random = RandomNumberGenerator.Create();
    static string folder, username, password, realm;
    static byte[] nonce;
    static Socket turn;
    static IPEndPoint turnServer;

    [STAThread]
    static void Main()
    {
        folder = AppDomain.CurrentDomain.BaseDirectory;
        bool first;
        Mutex single = new Mutex(true, "WarbandCoopKopru", out first);
        if (!first) return;
        try
        {
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072;
            Settings["oyun"] = "mb_warband_wse2.exe";
            Settings["arguman"] = "--module Native --no-intro --address 127.0.0.1 --campaign";
            Settings["baglan_arguman"] = "--module Native --no-intro --address 127.0.0.1";
            Settings["savas_sunucusu"] = "mb_warband_wse2_dedicated_campaign.exe";
            Settings["savas_arguman"] = "--config-path server_config.ini -r Native.txt --module Native";
            Settings["savas2"] = "mb_warband_wse2_dedicated.exe";
            Settings["savas2_arguman"] = "--config-path server_config.ini -r Native_battle.txt --module Native";
            Settings["sunucu"] = "https://warbandultimate.h6hamzabayram.workers.dev";
            string extra = Path.Combine(folder, "ayar.txt");
            if (File.Exists(extra))
                foreach (string line in File.ReadAllLines(extra))
                {
                    int split = line.IndexOf('=');
                    string value = line.Substring(split + 1).Trim();
                    if (split > 0 && !value.Contains("ADRESIN")) Settings[line.Substring(0, split).Trim()] = value;
                }
            IPAddress address = Array.Find(Dns.GetHostAddresses("turn.cloudflare.com"), a => a.AddressFamily == AddressFamily.InterNetwork);
            turnServer = new IPEndPoint(address, 3478);
            if (!ChooseRoom()) return;
            Start(() =>
            {
                while (role.Length == 0) Thread.Sleep(500);
                while (true)
                {
                    bool host = role == "host";
                    try
                    {
                        if (!host) StopServer();
                        turn = NewSocket(new IPEndPoint(IPAddress.Any, 0));
                        if (host) Host();
                        else Join();
                    }
                    catch (Exception error) { Log(error.ToString()); }
                    if (turn != null) turn.Close();
                    Thread.Sleep(5000);
                }
            });
            string ini = Path.Combine(folder, "coop.ini");
            if (!File.Exists(ini)) File.Copy(Path.Combine(folder, "coop.ini.example"), ini);
            File.WriteAllText(ini, Regex.Replace(File.ReadAllText(ini), "(?m)^HostIP=[^\r\n]*", "HostIP=127.0.0.1"));
            Thread.Sleep(5000);
            Play();
            GC.KeepAlive(single);
        }
        catch (Exception error)
        {
            Log(error.ToString());
            MessageBox.Show(error.Message, "Warband Co-op");
        }
    }

    static bool ChooseRoom()
    {
        Form form = new Form();
        form.Text = "Warband Co-op";
        form.Width = 300;
        form.Height = 170;
        TextBox code = new TextBox();
        Button join = new Button();
        join.Text = "Odaya Katil (kodu yukari yaz)";
        Button create = new Button();
        create.Text = "Oda Kur";
        code.Dock = join.Dock = create.Dock = DockStyle.Top;
        join.Height = create.Height = 40;
        form.Controls.Add(join);
        form.Controls.Add(code);
        form.Controls.Add(create);
        string side = "";
        create.Click += delegate
        {
            side = "host";
            room = new Random().Next(100, 1000).ToString();
            form.Close();
        };
        join.Click += delegate
        {
            if (code.Text.Trim().Length == 0) return;
            side = "join";
            room = code.Text.Trim();
            form.Close();
        };
        form.ShowDialog();
        role = side;
        return side.Length > 0;
    }

    static void Play()
    {
        bool host = role == "host";
        List<Process> servers = new List<Process>();
        NotifyIcon tray = new NotifyIcon();
        tray.Icon = System.Drawing.SystemIcons.Application;
        tray.Text = "Warband Co-op - Oda " + room;
        tray.Visible = true;
        try
        {
            if (host)
            {
                Clipboard.SetText(room);
                tray.ShowBalloonTip(10000, "Oda kodu: " + room, "Kod panoya kopyalandi.", ToolTipIcon.Info);
                Listen();
                CloseOld(Path.Combine(folder, "mb_warband_wse2_dedicated_campaign.exe"));
                CloseOld(Path.Combine(folder, "mb_warband_wse2_dedicated.exe"));
                for (int slot = 0; slot < Slots; slot++) idle[slot] = DateTime.MaxValue;
                servers.Add(Hidden("mb_warband_wse2_dedicated_campaign.exe", "--config-path server_config.ini -r Configs\\CampaignCoop.txt --module NativeCoop --load-game --save-no 0", null));
                Thread.Sleep(3000);
                opened = DateTime.UtcNow;
                Manage();
                Thread.Sleep(2000);
            }
            ProcessStartInfo info = new ProcessStartInfo(Path.Combine(folder, "mb_warband_wse2.exe"), "--module NativeCoop");
            info.WorkingDirectory = folder;
            info.UseShellExecute = false;
            Process client = Process.Start(info);
            while (!client.WaitForExit(500))
            {
                if (host) Manage();
                Hide(servers);
                Hide(pool);
                Hide(rooms);
            }
            for (int i = 0; host && i < 60; i++)
            {
                Manage();
                Hide(pool);
                Hide(rooms);
                Thread.Sleep(500);
            }
        }
        finally
        {
            foreach (Process process in servers)
                if (!process.HasExited) process.Kill();
            foreach (Process process in pool)
                if (process != null && !process.HasExited) process.Kill();
            foreach (Process process in rooms)
                if (process != null && !process.HasExited) process.Kill();
            tray.Dispose();
        }
    }

    static Process Hidden(string name, string arguments, string slot)
    {
        string path = Path.Combine(folder, name);
        ProcessStartInfo info = new ProcessStartInfo(path, arguments);
        info.WorkingDirectory = folder;
        info.UseShellExecute = false;
        info.WindowStyle = ProcessWindowStyle.Hidden;
        if (slot != null) info.EnvironmentVariables["COOP_BATTLE_SLOT"] = slot;
        return Process.Start(info);
    }

    static string SceneName(int number)
    {
        int index = 0;
        foreach (string line in File.ReadAllLines(Path.Combine(folder, "Modules", "NativeCoop", "scenes.txt")))
        {
            if (!line.StartsWith("scn_")) continue;
            if (index++ == number) return line.Split(' ')[0].Substring(4);
        }
        return null;
    }

    static string Visit(int number, int player)
    {
        string name = SceneName(number);
        if (name == null) return "0";
        int room = -1;
        int wait = 1000;
        lock (roomLock)
        {
            for (int i = 0; i < Rooms; i++)
                if (rooms[i] != null && !rooms[i].HasExited && roomScene[i] == number) room = i;
            if (room < 0)
            {
                for (int i = 0; i < Rooms && room < 0; i++)
                    if (rooms[i] == null || rooms[i].HasExited) room = i;
                if (room < 0)
                {
                    room = 0;
                    for (int i = 1; i < Rooms; i++)
                        if (roomUsed[i] < roomUsed[room]) room = i;
                    rooms[room].Kill();
                    rooms[room].WaitForExit(3000);
                }
                string config = "VisitRoom_" + room + ".txt";
                File.WriteAllLines(Path.Combine(folder, "Configs", config), new string[] {
                    "set_server_name VisitRoom" + room,
                    "set_mission multiplayer_du",
                    "set_max_players 16 16",
                    "set_map " + name,
                    "add_factions fac_kingdom_1 fac_kingdom_1",
                    "add_factions fac_kingdom_2 fac_kingdom_2",
                    "set_map_time_limit 100000",
                    "set_friendly_fire 0",
                    "set_melee_friendly_fire 0",
                    "set_port " + (7249 + 2 * room),
                    "set_add_to_game_servers_list 0",
                    "set_server_log_folder Logs",
                    "start" });
                rooms[room] = Hidden("mb_warband_wse2_dedicated.exe", "-r Configs\\" + config + " --module NativeCoop", "3");
                roomScene[room] = number;
                roomSeen[room] = false;
                wait = 8000;
                Log("Gezme sunucusu acildi " + name);
            }
            roomUsed[room] = DateTime.UtcNow;
        }
        Thread.Sleep(wait);
        return "1|" + player + "|" + (7249 + 2 * room);
    }

    static void Listen()
    {
        try
        {
            TcpListener listener = new TcpListener(IPAddress.Loopback, ReportPort);
            listener.Start();
            Start(() => Serve(listener));
        }
        catch (SocketException error) { Log(error.Message); }
    }

    static void CloseEmptyRooms()
    {
        lock (roomLock)
        {
            for (int i = 0; i < Rooms; i++)
            {
                if (rooms[i] == null || rooms[i].HasExited || !roomSeen[i]) continue;
                if ((DateTime.UtcNow - roomUsed[i]).TotalSeconds <= 90) continue;
                rooms[i].Kill();
                rooms[i] = null;
                Log("Gezme sunucusu kapatildi " + i);
            }
        }
    }

    static void Manage()
    {
        CloseEmptyRooms();
        DateTime now = DateTime.UtcNow;
        int mask = busy;
        bool[] wanted = new bool[Slots];
        if (mask < 0)
        {
            wanted[0] = true;
            wanted[1] = (now - opened).TotalSeconds > 90;
        }
        else
        {
            bool spare = false;
            for (int slot = 0; slot < Slots; slot++)
            {
                if ((mask & (1 << slot)) != 0) wanted[slot] = true;
                else if (!spare) wanted[slot] = spare = true;
            }
        }
        for (int slot = 0; slot < Slots; slot++)
        {
            bool running = pool[slot] != null && !pool[slot].HasExited;
            if (wanted[slot])
            {
                idle[slot] = DateTime.MaxValue;
                if (!running && (now - launched[slot]).TotalSeconds > 10)
                {
                    launched[slot] = now;
                    pool[slot] = Hidden("mb_warband_wse2_dedicated.exe", "-r Configs\\BattleServer_" + slot + ".txt --module NativeCoop", slot.ToString());
                    Log("Savas sunucusu acildi " + slot);
                }
            }
            else if (running)
            {
                if (idle[slot] == DateTime.MaxValue) idle[slot] = now;
                else if ((now - idle[slot]).TotalSeconds > 30)
                {
                    pool[slot].Kill();
                    pool[slot] = null;
                    Log("Savas sunucusu kapatildi " + slot);
                }
            }
        }
    }

    static void Hide(IEnumerable<Process> servers)
    {
        foreach (Process process in servers)
        {
            if (process == null || process.HasExited) continue;
            process.Refresh();
            if (process.MainWindowHandle != IntPtr.Zero) ShowWindow(process.MainWindowHandle, 0);
        }
    }

    static void Log(string text)
    {
        try
        {
            lock (Settings) File.AppendAllText(Path.Combine(folder, "kopru_log.txt"), DateTime.Now.ToString("HH:mm:ss ") + text + Environment.NewLine);
        }
        catch (IOException) { }
    }

    static Socket NewSocket(IPEndPoint local)
    {
        Socket socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.IOControl(-1744830452, new byte[4], null);
        socket.Bind(local);
        return socket;
    }

    static void Start(ThreadStart work)
    {
        Thread thread = new Thread(work);
        thread.IsBackground = true;
        thread.Start();
    }

    static string Http(string path)
    {
        using (WebClient client = new WebClient())
        {
            client.Encoding = Encoding.UTF8;
            return client.DownloadString(Settings["sunucu"].TrimEnd('/') + path);
        }
    }

    static void Serve(TcpListener listener)
    {
        while (true)
        {
            TcpClient client = listener.AcceptTcpClient();
            ThreadPool.QueueUserWorkItem(state => Reply(client));
        }
    }

    static void Reply(TcpClient client)
    {
        try
        {
            using (client)
            {
                NetworkStream stream = client.GetStream();
                stream.ReadTimeout = 5000;
                MemoryStream request = new MemoryStream();
                byte[] buffer = new byte[4096];
                string text = "";
                while (text.IndexOf("\r\n\r\n", StringComparison.Ordinal) < 0 && request.Length < 65536)
                {
                    int length = stream.Read(buffer, 0, buffer.Length);
                    if (length == 0) return;
                    request.Write(buffer, 0, length);
                    text = Encoding.UTF8.GetString(request.ToArray());
                }
                int start = text.IndexOf(' ') + 1;
                int end = text.IndexOf(" HTTP/", StringComparison.Ordinal);
                if (start <= 0 || end <= start) return;
                byte[] body = Encoding.UTF8.GetBytes(Forward(text.Substring(start, end - start).Replace(" ", "%20")));
                byte[] head = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: " + body.Length + "\r\nConnection: close\r\n\r\n");
                stream.Write(head, 0, head.Length);
                stream.Write(body, 0, body.Length);
            }
        }
        catch (Exception error) { Log(error.Message); }
    }

    static string Forward(string target)
    {
        int mark = target.IndexOf('?');
        string path = mark < 0 ? target : target.Substring(0, mark);
        if (path == "/visit")
        {
            Match request = Regex.Match(target, "[?&]s=([0-9]{1,6})&p=([0-9]{1,3})(&|$)");
            if (!request.Success) return "0";
            return Visit(int.Parse(request.Groups[1].Value), int.Parse(request.Groups[2].Value));
        }
        if (path == "/room")
        {
            Match report = Regex.Match(target, "[?&]n=([0-9]{1,3})&i=VisitRoom([0-9])(&|$)");
            int index = report.Success ? int.Parse(report.Groups[2].Value) : Rooms;
            if (index < Rooms)
                lock (roomLock)
                {
                    roomSeen[index] = true;
                    if (report.Groups[1].Value != "0") roomUsed[index] = DateTime.UtcNow;
                }
            return "0";
        }
        if (path == "/slots")
        {
            Match report = Regex.Match(target, "[?&]m=([0-9]{1,2})(&|$)");
            if (report.Success) busy = int.Parse(report.Groups[1].Value);
            return "0";
        }
        if (path == "/battle")
        {
            Start(Battle);
            return "0";
        }
        if (path == "/done")
        {
            Start(() =>
            {
                Thread.Sleep(5000);
                if (battle != null && !battle.HasExited) battle.Kill();
            });
            return "0";
        }
        if (path == "/whoami") return player.Length == 0 ? "0" : "7787|" + player;
        Match named = Regex.Match(target, "[?&]n=([^&]*)");
        if (path == "/sync" && named.Success) player = Uri.UnescapeDataString(named.Groups[1].Value);
        if (path == "/sync" || path == "/b/add" || path == "/b/gear" || path == "/b/info" || path == "/b/result")
        {
            Match match = Regex.Match(target, "[?&]r=([0-9]{3,4})(&|$)");
            if (match.Success) Remember(match.Groups[1].Value);
        }
        if (path == "/sync")
        {
            Match side = Regex.Match(target, "[?&]h=([01])(&|$)");
            if (side.Success) role = side.Groups[1].Value == "1" ? "host" : "join";
        }
        string answer = Ask(target);
        if (answer == null && (path == "/b/add" || path == "/b/gear" || path == "/b/end")) answer = Ask(target);
        return answer ?? "0";
    }

    static void Remember(string value)
    {
        lock (Waiting)
        {
            if (room == value) return;
            room = value;
            try { File.WriteAllText(Path.Combine(folder, "oda.txt"), value); }
            catch (IOException error) { Log(error.Message); }
        }
    }

    static ClientWebSocket Connect(string wanted)
    {
        if (channel != null && channelRoom == wanted && channel.State == WebSocketState.Open) return channel;
        if (channel != null) channel.Abort();
        channel = null;
        string address = "ws" + Settings["sunucu"].TrimEnd('/').Substring(4) + "/ws?r=" + wanted;
        ClientWebSocket fresh = new ClientWebSocket();
        if (!fresh.ConnectAsync(new Uri(address), CancellationToken.None).Wait(8000))
        {
            fresh.Abort();
            throw new Exception("Sunucuya baglanilamadi.");
        }
        channel = fresh;
        channelRoom = wanted;
        Start(() => Receive(fresh));
        return fresh;
    }

    static void Receive(ClientWebSocket source)
    {
        byte[] buffer = new byte[8192];
        MemoryStream message = new MemoryStream();
        try
        {
            while (source.State == WebSocketState.Open)
            {
                WebSocketReceiveResult part = source.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None).Result;
                if (part.MessageType == WebSocketMessageType.Close) break;
                message.Write(buffer, 0, part.Count);
                if (!part.EndOfMessage) continue;
                string text = Encoding.UTF8.GetString(message.ToArray());
                message.SetLength(0);
                int space = text.IndexOf(' ');
                int id;
                if (space < 0 || !int.TryParse(text.Substring(0, space), out id)) continue;
                lock (Waiting)
                {
                    Waiter waiter;
                    if (Waiting.TryGetValue(id, out waiter))
                    {
                        waiter.Answer = text.Substring(space + 1);
                        waiter.Done.Set();
                    }
                }
            }
        }
        catch (Exception error) { Log(error.Message); }
        source.Abort();
    }

    static string Ask(string path)
    {
        string wanted = room;
        if (wanted.Length == 0) return null;
        Waiter waiter = new Waiter();
        int id = Interlocked.Increment(ref sequence);
        lock (Waiting) Waiting[id] = waiter;
        try
        {
            lock (Link)
            {
                ClientWebSocket target = Connect(wanted);
                byte[] data = Encoding.UTF8.GetBytes(id + " " + path);
                if (!target.SendAsync(new ArraySegment<byte>(data), WebSocketMessageType.Text, true, CancellationToken.None).Wait(5000))
                    target.Abort();
            }
            waiter.Done.WaitOne(5000);
        }
        catch (Exception error) { Log(error.Message); }
        lock (Waiting) Waiting.Remove(id);
        return waiter.Answer;
    }

    static void Put16(Stream stream, int value)
    {
        stream.WriteByte((byte)(value >> 8));
        stream.WriteByte((byte)value);
    }

    static void PutAttribute(Stream stream, int type, byte[] value)
    {
        Put16(stream, type);
        Put16(stream, value.Length);
        stream.Write(value, 0, value.Length);
        for (int i = value.Length; i % 4 != 0; i++) stream.WriteByte(0);
    }

    static byte[] XorAddress(IPEndPoint point)
    {
        byte[] ip = point.Address.GetAddressBytes();
        byte[] value = new byte[8];
        value[1] = 1;
        value[2] = (byte)((point.Port >> 8) ^ 0x21);
        value[3] = (byte)(point.Port ^ 0x12);
        for (int i = 0; i < 4; i++) value[4 + i] = (byte)(ip[i] ^ Cookie[i]);
        return value;
    }

    static IPEndPoint ReadAddress(byte[] value)
    {
        byte[] ip = new byte[4];
        for (int i = 0; i < 4; i++) ip[i] = (byte)(value[4 + i] ^ Cookie[i]);
        int port = ((value[2] ^ 0x21) << 8) | (value[3] ^ 0x12);
        return new IPEndPoint(new IPAddress(ip), port);
    }

    static byte[] Build(int type, bool signed, params KeyValuePair<int, byte[]>[] attributes)
    {
        MemoryStream body = new MemoryStream();
        foreach (KeyValuePair<int, byte[]> item in attributes) PutAttribute(body, item.Key, item.Value);
        byte[] currentNonce = nonce;
        if (signed)
        {
            PutAttribute(body, 0x0006, Encoding.UTF8.GetBytes(username));
            PutAttribute(body, 0x0014, Encoding.UTF8.GetBytes(realm));
            PutAttribute(body, 0x0015, currentNonce);
        }
        byte[] id = new byte[12];
        lock (Random) Random.GetBytes(id);
        MemoryStream message = new MemoryStream();
        Put16(message, type);
        Put16(message, (int)body.Length + (signed ? 24 : 0));
        message.Write(Cookie, 0, 4);
        message.Write(id, 0, 12);
        body.WriteTo(message);
        if (signed)
        {
            byte[] key = MD5.Create().ComputeHash(Encoding.UTF8.GetBytes(username + ":" + realm + ":" + password));
            byte[] hash = new HMACSHA1(key).ComputeHash(message.ToArray());
            PutAttribute(message, 0x0008, hash);
        }
        return message.ToArray();
    }

    static KeyValuePair<int, byte[]> Pair(int type, byte[] value)
    {
        return new KeyValuePair<int, byte[]>(type, value);
    }

    static Packet Parse(byte[] data, int length)
    {
        if (length < 20 || data[4] != 0x21 || data[5] != 0x12 || data[6] != 0xA4 || data[7] != 0x42) return null;
        Packet message = new Packet();
        message.Type = (data[0] << 8) | data[1];
        Array.Copy(data, 8, message.Id, 0, 12);
        int offset = 20;
        while (offset + 4 <= length)
        {
            int type = (data[offset] << 8) | data[offset + 1];
            int size = (data[offset + 2] << 8) | data[offset + 3];
            if (offset + 4 + size > length) break;
            byte[] value = new byte[size];
            Array.Copy(data, offset + 4, value, 0, size);
            message.Attributes[type] = value;
            offset += 4 + ((size + 3) & ~3);
        }
        return message;
    }

    static Packet Request(byte[] packet)
    {
        byte[] buffer = new byte[2048];
        turn.ReceiveTimeout = 2000;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            turn.SendTo(packet, turnServer);
            try
            {
                EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                Packet reply = Parse(buffer, turn.ReceiveFrom(buffer, ref from));
                if (reply != null) return reply;
            }
            catch (SocketException) { }
        }
        throw new Exception("turn.cloudflare.com cevap vermiyor.");
    }

    static bool StartsWithProbe(byte[] data, int length)
    {
        if (length < Probe.Length) return false;
        for (int i = 0; i < Probe.Length; i++)
            if (data[i] != Probe[i]) return false;
        return true;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool SetForegroundWindow(IntPtr window);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool ShowWindow(IntPtr window, int command);

    static void Battle()
    {
        if (battle != null && !battle.HasExited) return;
        battle = Launch("oyun", "baglan_arguman", false);
        if (battle == null) return;
        Thread.Sleep(1500);
        game.Refresh();
        ShowWindow(game.MainWindowHandle, 6);
        battle.WaitForExit();
        if (game.HasExited) return;
        game.Refresh();
        ShowWindow(game.MainWindowHandle, 9);
        SetForegroundWindow(game.MainWindowHandle);
    }

    static void StopServer()
    {
        if (server != null && !server.HasExited) server.Kill();
        server = null;
        if (battleServer != null && !battleServer.HasExited) battleServer.Kill();
        battleServer = null;
    }

    static void CloseOld(string path)
    {
        foreach (Process old in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(path)))
        {
            try
            {
                if (string.Equals(old.MainModule.FileName, path, StringComparison.OrdinalIgnoreCase)) old.Kill();
            }
            catch (Exception error) { Log(error.Message); }
        }
    }

    static Process Launch(string pathKey, string argumentKey, bool hidden)
    {
        string path, arguments;
        if (!Settings.TryGetValue(pathKey, out path) || path.Length == 0) return null;
        Settings.TryGetValue(argumentKey, out arguments);
        path = Path.Combine(folder, path);
        ProcessStartInfo info = new ProcessStartInfo(path, arguments ?? "");
        info.WorkingDirectory = Path.GetDirectoryName(path);
        if (hidden)
        {
            CloseOld(path);
            info.UseShellExecute = false;
            info.CreateNoWindow = true;
            info.WindowStyle = ProcessWindowStyle.Hidden;
        }
        return Process.Start(info);
    }

    static void Host()
    {
        string[] login = Http("/turn").Split('\n');
        username = login[0];
        password = login[1];
        KeyValuePair<int, byte[]> udp = Pair(0x0019, new byte[] { 17, 0, 0, 0 });
        Packet reply = Request(Build(0x0003, false, udp));
        if (!reply.Attributes.ContainsKey(0x0015)) throw new Exception("TURN kimlik istegi alinamadi.");
        realm = Encoding.UTF8.GetString(reply.Attributes[0x0014]);
        nonce = reply.Attributes[0x0015];
        reply = Request(Build(0x0003, true, udp));
        if (reply.Type != 0x0103) throw new Exception("TURN yer ayirma basarisiz.");
        IPEndPoint relay = ReadAddress(reply.Attributes[0x0016]);
        Log("Aktarma adresi " + relay);
        TurnLoop(relay);
    }

    static void TurnLoop(IPEndPoint relay)
    {
        Locals.Clear();
        List<IPAddress> peers = new List<IPAddress>();
        bool changed = false;
        Start(() =>
        {
            while (role == "host")
            {
                try
                {
                    string list = Ask("/host?relay=" + relay) ?? "";
                    lock (peers)
                    {
                        foreach (string line in list.Split(new char[] { '\n' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            IPAddress ip = IPAddress.Parse(line);
                            if (!peers.Contains(ip))
                            {
                                peers.Add(ip);
                                changed = true;
                                Log("Oyuncu " + ip);
                            }
                        }
                    }
                }
                catch (Exception error) { Log(error.Message); }
                Thread.Sleep(3000);
            }
        });
        byte[] buffer = new byte[65536];
        DateTime permitted = DateTime.UtcNow;
        DateTime refreshed = DateTime.UtcNow;
        turn.ReceiveTimeout = 500;
        while (role == "host")
        {
            try
            {
                lock (peers)
                {
                    if (peers.Count > 0 && (changed || (DateTime.UtcNow - permitted).TotalSeconds > 120))
                    {
                        foreach (IPAddress ip in peers)
                            turn.SendTo(Build(0x0008, true, Pair(0x0012, XorAddress(new IPEndPoint(ip, 0)))), turnServer);
                        changed = false;
                        permitted = DateTime.UtcNow;
                    }
                }
                if ((DateTime.UtcNow - refreshed).TotalSeconds > 240)
                {
                    turn.SendTo(Build(0x0004, true, Pair(0x000D, new byte[] { 0, 0, 2, 88 })), turnServer);
                    refreshed = DateTime.UtcNow;
                }
                EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                Packet message = Parse(buffer, turn.ReceiveFrom(buffer, ref from));
                if (message == null) continue;
                if (message.Attributes.ContainsKey(0x0009))
                {
                    byte[] code = message.Attributes[0x0009];
                    Log("TURN hata " + (code[2] * 100 + code[3]));
                    if (code[2] == 4 && code[3] == 38)
                    {
                        nonce = message.Attributes[0x0015];
                        changed = true;
                        refreshed = DateTime.MinValue;
                    }
                }
                if (message.Type == 0x0017) Deliver(ReadAddress(message.Attributes[0x0012]), message.Attributes[0x0013]);
            }
            catch (SocketException) { }
            catch (Exception error) { Log(error.ToString()); }
        }
    }

    static void SendToPeer(IPEndPoint peer, byte[] data)
    {
        turn.SendTo(Build(0x0016, false, Pair(0x0012, XorAddress(peer)), Pair(0x0013, data)), turnServer);
    }

    static void Deliver(IPEndPoint peer, byte[] data)
    {
        if (StartsWithProbe(data, data.Length))
        {
            SendToPeer(peer, data);
            return;
        }
        if (data.Length < 2 || data[0] >= Ports.Length) return;
        byte channel = data[0];
        string key = peer + "/" + channel;
        Socket local;
        if (!Locals.TryGetValue(key, out local))
        {
            local = NewSocket(new IPEndPoint(IPAddress.Loopback, 0));
            local.Connect(IPAddress.Loopback, Ports[channel]);
            Locals[key] = local;
            Socket source = local;
            Start(() =>
            {
                byte[] buffer = new byte[65536];
                while (true)
                {
                    try
                    {
                        int length = source.Receive(buffer);
                        byte[] packet = new byte[length + 1];
                        packet[0] = channel;
                        Array.Copy(buffer, 0, packet, 1, length);
                        SendToPeer(peer, packet);
                    }
                    catch (SocketException) { Thread.Sleep(20); }
                    catch (ObjectDisposedException) { return; }
                }
            });
        }
        local.Send(data, 1, data.Length - 1, SocketFlags.None);
    }

    static IPEndPoint ReadRelay(string text)
    {
        string[] parts = text.Split(':');
        return new IPEndPoint(IPAddress.Parse(parts[0]), int.Parse(parts[1]));
    }

    static void Join()
    {
        Packet reply = Request(Build(0x0001, false));
        string ip = ReadAddress(reply.Attributes[0x0020]).Address.ToString();
        string path = "/join?ip=" + ip;
        string answer = Ask(path);
        while (string.IsNullOrEmpty(answer))
        {
            Thread.Sleep(3000);
            answer = Ask(path);
        }
        IPEndPoint relay = ReadRelay(answer);
        Socket[] ports = Array.ConvertAll(Ports, p => NewSocket(new IPEndPoint(IPAddress.Loopback, p)));
        EndPoint[] players = new EndPoint[Ports.Length];
        Stopwatch clock = Stopwatch.StartNew();
        turn.ReceiveTimeout = 0;
        Start(() =>
        {
            byte[] buffer = new byte[65536];
            while (true)
            {
                try
                {
                    EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                    int length = turn.ReceiveFrom(buffer, ref from);
                    if (!from.Equals(relay)) continue;
                    if (length == 12 && StartsWithProbe(buffer, length))
                        Log("Ping " + (int)(clock.Elapsed.TotalMilliseconds - BitConverter.ToDouble(buffer, 4)) + " ms");
                    else if (length > 1 && buffer[0] < Ports.Length && players[buffer[0]] != null)
                        ports[buffer[0]].SendTo(buffer, 1, length - 1, SocketFlags.None, players[buffer[0]]);
                }
                catch (SocketException) { Thread.Sleep(20); }
                catch (ObjectDisposedException) { return; }
            }
        });
        for (int i = 0; i < Ports.Length; i++)
        {
            int channel = i;
            Start(() =>
            {
                byte[] buffer = new byte[65536];
                buffer[0] = (byte)channel;
                while (true)
                {
                    try
                    {
                        EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                        int length = ports[channel].ReceiveFrom(buffer, 1, buffer.Length - 1, SocketFlags.None, ref from);
                        players[channel] = from;
                        turn.SendTo(buffer, length + 1, SocketFlags.None, relay);
                    }
                    catch (SocketException) { Thread.Sleep(20); }
                    catch (ObjectDisposedException) { return; }
                }
            });
        }
        int tick = 0;
        while (role == "join")
        {
            try
            {
                if (tick % 10 == 0)
                {
                    byte[] probe = new byte[12];
                    Array.Copy(Probe, probe, 4);
                    Array.Copy(BitConverter.GetBytes(clock.Elapsed.TotalMilliseconds), 0, probe, 4, 8);
                    turn.SendTo(probe, relay);
                }
                if (++tick % 20 == 0)
                {
                    answer = Ask(path);
                    if (!string.IsNullOrEmpty(answer)) relay = ReadRelay(answer);
                }
            }
            catch (Exception error) { Log(error.Message); }
            Thread.Sleep(1000);
        }
        foreach (Socket port in ports) port.Close();
    }
}

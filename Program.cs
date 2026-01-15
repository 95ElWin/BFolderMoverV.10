using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;

class Program
{
    static RootConfig config;

    static string debugRoot = @"C:\Abak\DebugSource\debug";
    static TimeSpan checkInterval = TimeSpan.FromSeconds(10);

    static void Main()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Console.Title = "AZS Combined Monitor v5 (FINAL)";
        Console.WriteLine("🖥 AZS Combined Monitor v5 başladı...\n");

        config = LoadConfig();

        while (true)
        {
            try
            {
                CheckDebugSource();
            }
            catch (Exception ex)
            {
                Console.WriteLine("❌ Ümumi xəta: " + ex.Message);
            }

            Thread.Sleep(checkInterval);
        }
    }

    // ================= CONFIG =================
    static RootConfig LoadConfig()
    {
        var json = File.ReadAllText("KassaMap.json");
        return JsonSerializer.Deserialize<RootConfig>(json)!;
    }

    // ================= MAIN =================
    static void CheckDebugSource()
    {
        if (!Directory.Exists(debugRoot))
            return;

        string iniPath = Path.Combine(debugRoot, "target.ini");
        if (!File.Exists(iniPath))
            return;

        var kassalar = ReadKassalarFromIni(iniPath);
        Console.WriteLine($"📥 Yeni debug tapıldı → {string.Join(", ", kassalar)}");

        bool allSuccess = true;

        foreach (var kassa in kassalar)
        {
            if (!config.Kassalar.ContainsKey(kassa))
            {
                Console.WriteLine($"⚠️ {kassa} config-də tapılmadı");
                allSuccess = false;
                continue;
            }

            try
            {
                DeployFlow(kassa);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"❌ {kassa} üçün xəta: {ex.Message}");
                allSuccess = false;
            }
        }

        if (allSuccess)
        {
            Directory.Delete(debugRoot, true);
            Console.WriteLine("🧹 Debug qovluğu silindi (bütün kassalar tamamlandı)\n");
        }
        else
        {
            Console.WriteLine("⚠️ Bəzi kassalar tamamlanmadı — debug saxlanıldı\n");
        }
    }

    // ================= DEPLOY =================
    static void DeployFlow(string kassa)
    {
        var cfg = config.Kassalar[kassa];

        string cDisk = cfg.CDiskPath;
        string activeDebug = Path.Combine(cDisk, "Debug");
        string updateDebug = Path.Combine(cDisk, "UpDate", "debug");
        string backupRoot = Path.Combine(cDisk, "BackUp");

        Console.WriteLine($"🔁 Deploy hazırlanır → {kassa}");
        Console.WriteLine("⏳ SQL yoxlanılır...");

        using var con = new SqlConnection(cfg.SqlConnection);
        con.Open();

        while (!IsSafeToDeploy(con))
        {
            Console.WriteLine("⛔ Satış aktivdir. Gözlənilir...");
            Thread.Sleep(5000);
        }

        Console.WriteLine("✅ SQL uyğun — deploy başlayır");

        bool isLocal = IsLocalMachine(cDisk);

        // 🔴 STOP AZS
        if (isLocal)
        {
            StopAzsLocal(activeDebug);
        }
        else
        {
            string ip = ExtractIpFromPath(cDisk);
            Console.WriteLine($"🌐 Agentə STOP göndərilir → {ip}");
            Console.WriteLine(SendAgent(ip, "STOP"));
            Thread.Sleep(2000);
        }

        // 🔴 UPDATE hazırla
        if (Directory.Exists(updateDebug))
            Directory.Delete(updateDebug, true);

        CopyDirectory(debugRoot, updateDebug);

        // 🔴 CONFIG qorunur
        if (isLocal)
            PreserveConfig(activeDebug, updateDebug);

        Directory.CreateDirectory(backupRoot);

        if (Directory.Exists(activeDebug))
        {
            string backup = Path.Combine(
                backupRoot,
                "Debug_" + DateTime.Now.ToString("yyyyMMdd_HHmmss"));

            Directory.Move(activeDebug, backup);
            Console.WriteLine("📦 Köhnə debug backup-a köçürüldü");
        }

        Directory.Move(updateDebug, activeDebug);

        // 🔴 START AZS
        if (isLocal)
        {
            StartAzsLocal(activeDebug);
        }
        else
        {
            string ip = ExtractIpFromPath(cDisk);
            Console.WriteLine($"🌐 Agentə START göndərilir → {ip}");
            Console.WriteLine(SendAgent(ip, "START"));
        }

        Console.WriteLine($"🚀 {kassa} deploy TAMAMLANDI ({(isLocal ? "LOKAL" : "AGENT")})");
    }

    // ================= AGENT TCP =================
    static string SendAgent(string ip, string cmd)
    {
        using TcpClient client = new TcpClient(ip, 9090);
        using NetworkStream stream = client.GetStream();

        byte[] data = Encoding.UTF8.GetBytes(cmd);
        stream.Write(data, 0, data.Length);

        byte[] buffer = new byte[256];
        int len = stream.Read(buffer, 0, buffer.Length);
        return Encoding.UTF8.GetString(buffer, 0, len);
    }

    // ================= HELPERS =================
    static bool IsLocalMachine(string path)
    {
        return !path.StartsWith(@"\\");
    }

    static string ExtractIpFromPath(string path)
    {
        return path.TrimStart('\\').Split('\\')[0];
    }

    static List<string> ReadKassalarFromIni(string path)
    {
        foreach (var line in File.ReadAllLines(path))
        {
            if (line.StartsWith("KASSA=", StringComparison.OrdinalIgnoreCase))
            {
                return line.Split('=')[1]
                    .Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Select(x => x.Trim())
                    .ToList();
            }
        }
        throw new Exception("target.ini içində KASSA tapılmadı");
    }

    static bool IsSafeToDeploy(SqlConnection con)
    {
        using var cmd = new SqlCommand(
            "SELECT COUNT(*) FROM SALES WHERE status NOT IN (0,4)", con);

        return (int)cmd.ExecuteScalar() == 0;
    }

    static void PreserveConfig(string activeDebug, string updateDebug)
    {
        string src = Path.Combine(activeDebug, "AZS.exe.config");
        string dst = Path.Combine(updateDebug, "AZS.exe.config");

        if (File.Exists(src))
        {
            File.Copy(src, dst, true);
            Console.WriteLine("🧩 AZS.exe.config qorundu");
        }
    }

    static void StopAzsLocal(string debugPath)
    {
        foreach (var p in Process.GetProcessesByName("AnyDesk"))
        {
            try
            {
                p.Kill();
                p.WaitForExit(3000);
                Console.WriteLine("🛑 AZS.exe bağlandı (local)");
            }
            catch { }
        }
    }

    static void StartAzsLocal(string debugPath)
    {
        string exe = Path.Combine(debugPath, "AnyDesk.exe");

        if (File.Exists(exe))
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = debugPath
            });
            Console.WriteLine("🚀 AZS.exe işə salındı (local)");
        }
    }

    static void CopyDirectory(string src, string dst)
    {
        Directory.CreateDirectory(dst);

        foreach (var f in Directory.GetFiles(src))
            File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), true);

        foreach (var d in Directory.GetDirectories(src))
            CopyDirectory(d, Path.Combine(dst, Path.GetFileName(d)));
    }
}

// ================= MODELS =================
class RootConfig
{
    public Dictionary<string, KassaConfig> Kassalar { get; set; }
}

class KassaConfig
{
    public string CDiskPath { get; set; }
    public string SqlConnection { get; set; }
}

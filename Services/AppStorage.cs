using System.IO;
using System.Text;
using System.Text.Json;
using PipeDown.Dsp;

namespace PipeDown.Services;

/// <summary>
/// Persistent storage manager for %LOCALAPPDATA%\PipeDown:
/// - settings.json              (UI, DSP, calibration &amp; routing preferences)
/// - target_tse_profile.bin     (VoxLock v2 FP16 cross-attention conditioning tensors for My Voice)
/// - target_embedding.bin       (WeSpeaker CAM++ 512-dim L2-normalized embedding for My Voice)
/// - blocked_embedding.bin      (WeSpeaker CAM++ 512-dim L2-normalized embedding for Blocked Voice)
/// - last_mic_state.json        (Managed by CoreAudioCrashJournal for fail-safe mic restoration)
/// </summary>
public static class AppStorage
{
    private const uint TseMagic = 0x54534450u; // "PDST"
    private const uint EmbMagic = 0x454D4450u; // "PDME"

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public static string GetAppDataDirectory()
    {
        try
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                string dir = Path.Combine(localAppData, "PipeDown");
                Directory.CreateDirectory(dir);
                return dir;
            }
        }
        catch { }

        string fallback = Path.Combine(AppContext.BaseDirectory, "AppData");
        try { Directory.CreateDirectory(fallback); } catch { }
        return fallback;
    }

    public static string SettingsPath => Path.Combine(GetAppDataDirectory(), "settings.json");
    public static string TargetTseProfilePath => Path.Combine(GetAppDataDirectory(), "target_tse_profile.bin");
    public static string TargetEmbeddingPath => Path.Combine(GetAppDataDirectory(), "target_embedding.bin");
    public static string BlockedEmbeddingPath => Path.Combine(GetAppDataDirectory(), "blocked_embedding.bin");
    public static string LastMicStatePath => Path.Combine(GetAppDataDirectory(), "last_mic_state.json");

    public static FilterSettings LoadSettings()
    {
        try
        {
            string path = SettingsPath;
            if (File.Exists(path))
            {
                string json = File.ReadAllText(path);
                var loaded = JsonSerializer.Deserialize<FilterSettings>(json, JsonOptions);
                if (loaded != null)
                    return loaded;
            }
        }
        catch { }

        return new FilterSettings();
    }

    public static void SaveSettings(FilterSettings settings)
    {
        try
        {
            string json = JsonSerializer.Serialize(settings, JsonOptions);
            WriteTextAtomic(SettingsPath, json);
        }
        catch { }
    }

    public static NeuralVoiceEnrollment LoadTargetTseEnrollment()
    {
        try
        {
            string path = TargetTseProfilePath;
            if (!File.Exists(path))
                return new NeuralVoiceEnrollment();

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var br = new BinaryReader(fs, Encoding.UTF8);

            uint magic = br.ReadUInt32();
            int ver = br.ReadInt32();
            if (magic != TseMagic || ver != 1)
                return new NeuralVoiceEnrollment();

            long ticks = br.ReadInt64();
            int phraseCount = br.ReadInt32();

            int[] enrShape = ReadIntArray(br);
            float[] enrData = ReadFloatArray(br);
            int[] kShape = ReadIntArray(br);
            float[] kData = ReadFloatArray(br);
            int[] vShape = ReadIntArray(br);
            float[] vData = ReadFloatArray(br);
            float[] warmup = ReadFloatArray(br);

            if (enrData.Length == 0 || kData.Length == 0 || vData.Length == 0)
                return new NeuralVoiceEnrollment();

            return new NeuralVoiceEnrollment
            {
                IsEnrolled = true,
                EnrolledAt = new DateTime(ticks, DateTimeKind.Utc).ToLocalTime(),
                PhraseCount = phraseCount,
                EnrollNShape = enrShape,
                EnrollNData = enrData,
                KShape = kShape,
                KData = kData,
                VShape = vShape,
                VData = vData,
                WarmupVoice16k = warmup
            };
        }
        catch
        {
            return new NeuralVoiceEnrollment();
        }
    }

    public static void SaveTargetTseEnrollment(NeuralVoiceEnrollment enrollment)
    {
        try
        {
            if (!enrollment.IsEnrolled || enrollment.EnrollNData.Length == 0)
            {
                DeleteFileSafe(TargetTseProfilePath);
                return;
            }

            string path = TargetTseProfilePath;
            string tmp = path + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var bw = new BinaryWriter(fs, Encoding.UTF8))
            {
                bw.Write(TseMagic);
                bw.Write(1);
                bw.Write(enrollment.EnrolledAt.ToUniversalTime().Ticks);
                bw.Write(enrollment.PhraseCount);

                WriteIntArray(bw, enrollment.EnrollNShape);
                WriteFloatArray(bw, enrollment.EnrollNData);
                WriteIntArray(bw, enrollment.KShape);
                WriteFloatArray(bw, enrollment.KData);
                WriteIntArray(bw, enrollment.VShape);
                WriteFloatArray(bw, enrollment.VData);
                WriteFloatArray(bw, enrollment.WarmupVoice16k);
                bw.Flush();
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite: true);
        }
        catch { }
    }

    public static SpeakerEmbeddingProfile LoadTargetEmbedding() => LoadEmbeddingFile(TargetEmbeddingPath);

    public static SpeakerEmbeddingProfile LoadBlockedEmbedding() => LoadEmbeddingFile(BlockedEmbeddingPath);

    public static void SaveTargetEmbedding(SpeakerEmbeddingProfile profile) => SaveEmbeddingFile(TargetEmbeddingPath, profile);

    public static void SaveBlockedEmbedding(SpeakerEmbeddingProfile profile) => SaveEmbeddingFile(BlockedEmbeddingPath, profile);

    public static void DeleteTargetVoiceFiles()
    {
        DeleteFileSafe(TargetTseProfilePath);
        DeleteFileSafe(TargetEmbeddingPath);
    }

    public static void DeleteBlockedVoiceFile()
    {
        DeleteFileSafe(BlockedEmbeddingPath);
    }

    private static SpeakerEmbeddingProfile LoadEmbeddingFile(string path)
    {
        try
        {
            if (!File.Exists(path))
                return new SpeakerEmbeddingProfile();

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var br = new BinaryReader(fs, Encoding.UTF8);

            uint magic = br.ReadUInt32();
            int ver = br.ReadInt32();
            if (magic != EmbMagic || ver != 1)
                return new SpeakerEmbeddingProfile();

            long ticks = br.ReadInt64();
            int windowCount = br.ReadInt32();
            float[] vec = ReadFloatArray(br);
            if (vec.Length == 0)
                return new SpeakerEmbeddingProfile();

            return new SpeakerEmbeddingProfile
            {
                IsEnrolled = true,
                EnrolledAt = new DateTime(ticks, DateTimeKind.Utc).ToLocalTime(),
                WindowCount = windowCount,
                Embedding = vec
            };
        }
        catch
        {
            return new SpeakerEmbeddingProfile();
        }
    }

    private static void SaveEmbeddingFile(string path, SpeakerEmbeddingProfile profile)
    {
        try
        {
            if (!profile.IsEnrolled || profile.Embedding.Length == 0)
            {
                DeleteFileSafe(path);
                return;
            }

            string tmp = path + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var bw = new BinaryWriter(fs, Encoding.UTF8))
            {
                bw.Write(EmbMagic);
                bw.Write(1);
                bw.Write(profile.EnrolledAt.ToUniversalTime().Ticks);
                bw.Write(profile.WindowCount);
                WriteFloatArray(bw, profile.Embedding);
                bw.Flush();
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite: true);
        }
        catch { }
    }

    internal static void WriteTextAtomic(string path, string content)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var sw = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
        {
            sw.Write(content);
            sw.Flush();
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmp, path, overwrite: true);
    }

    internal static void DeleteFileSafe(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch { }
    }

    private static void WriteIntArray(BinaryWriter bw, int[] arr)
    {
        bw.Write(arr.Length);
        for (int i = 0; i < arr.Length; i++)
            bw.Write(arr[i]);
    }

    private static int[] ReadIntArray(BinaryReader br)
    {
        int len = br.ReadInt32();
        if (len <= 0 || len > 16) return [];
        int[] arr = new int[len];
        for (int i = 0; i < len; i++)
            arr[i] = br.ReadInt32();
        return arr;
    }

    private static void WriteFloatArray(BinaryWriter bw, float[] arr)
    {
        bw.Write(arr.Length);
        if (arr.Length == 0) return;
        byte[] raw = new byte[arr.Length * sizeof(float)];
        Buffer.BlockCopy(arr, 0, raw, 0, raw.Length);
        bw.Write(raw);
    }

    private static float[] ReadFloatArray(BinaryReader br)
    {
        int len = br.ReadInt32();
        if (len <= 0 || len > 16_000_000) return [];
        byte[] raw = br.ReadBytes(len * sizeof(float));
        if (raw.Length != len * sizeof(float)) return [];
        float[] arr = new float[len];
        Buffer.BlockCopy(raw, 0, arr, 0, raw.Length);
        return arr;
    }
}

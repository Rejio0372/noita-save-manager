using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using Microsoft.Win32;

namespace NoitaWorldTool {
    // =========================================================================
    // FastLZ (Level 1 compress, Level 1 & 2 decompress) - ported from fastlz.c
    // =========================================================================
    static class FastLZ {
        const int MAX_COPY = 32;
        const int MAX_LEN = 264;
        const int MAX_L1_DISTANCE = 8192;
        const int MAX_L2_DISTANCE = 8191;
        const int HASH_LOG = 13;
        const int HASH_SIZE = 1 << HASH_LOG;
        const int HASH_MASK = HASH_SIZE - 1;

        static uint ReadU32LE(byte[] b, int p) {
            return (uint)b[p] | ((uint)b[p + 1] << 8) | ((uint)b[p + 2] << 16) | ((uint)b[p + 3] << 24);
        }

        static int Hash(uint v) {
            uint h = (uint)((v * 2654435769UL) >> (32 - HASH_LOG));
            return (int)(h & HASH_MASK);
        }

        static int WriteLiterals(byte[] src, int srcPos, int runs, byte[] dst, int dstPos) {
            while (runs >= MAX_COPY) {
                dst[dstPos++] = MAX_COPY - 1;
                Buffer.BlockCopy(src, srcPos, dst, dstPos, MAX_COPY);
                srcPos += MAX_COPY;
                dstPos += MAX_COPY;
                runs -= MAX_COPY;
            }
            if (runs > 0) {
                dst[dstPos++] = (byte)(runs - 1);
                Buffer.BlockCopy(src, srcPos, dst, dstPos, runs);
                dstPos += runs;
            }
            return dstPos;
        }

        static int WriteMatchL1(int len, int distance, byte[] op, int opPos) {
            distance--;
            while (len > MAX_LEN - 2) {
                op[opPos++] = (byte)((7 << 5) + (distance >> 8));
                op[opPos++] = (byte)(MAX_LEN - 2 - 7 - 2);
                op[opPos++] = (byte)(distance & 255);
                len -= MAX_LEN - 2;
            }
            if (len < 7) {
                op[opPos++] = (byte)((len << 5) + (distance >> 8));
                op[opPos++] = (byte)(distance & 255);
            } else {
                op[opPos++] = (byte)((7 << 5) + (distance >> 8));
                op[opPos++] = (byte)(len - 7);
                op[opPos++] = (byte)(distance & 255);
            }
            return opPos;
        }

        public static byte[] CompressLevel1(byte[] input) {
            int length = input.Length;
            byte[] output = new byte[Math.Max(66, (int)(length * 1.1) + 64)];
            if (length < 16) {
                int end = WriteLiterals(input, 0, length, output, 0);
                byte[] small = new byte[end];
                Buffer.BlockCopy(output, 0, small, 0, end);
                return small;
            }

            int ip = 0;
            int ip_bound = length - 4;
            int ip_limit = length - 12 - 1;
            int op = 0;
            int[] htab = new int[HASH_SIZE];
            int anchor = ip;
            ip += 2;

            while (ip < ip_limit) {
                int r;
                int distance;
                uint seq, cmp;
                do {
                    seq = ReadU32LE(input, ip) & 0xFFFFFFu;
                    int h = Hash(seq);
                    r = htab[h];
                    htab[h] = ip;
                    distance = ip - r;
                    cmp = (distance > 0 && distance < MAX_L1_DISTANCE) ? (ReadU32LE(input, r) & 0xFFFFFFu) : 0x1000000u;
                    if (ip >= ip_limit) break;
                    ip++;
                } while (seq != cmp);

                if (ip >= ip_limit) break;
                ip--;

                if (ip > anchor) {
                    op = WriteLiterals(input, anchor, ip - anchor, output, op);
                }

                int p = r + 3;
                int q = ip + 3;
                while (q < ip_bound && input[p] == input[q]) { p++; q++; }
                int len = (p - (r + 3)) + 1;
                op = WriteMatchL1(len, distance, output, op);

                ip += len;
                uint seq2 = ReadU32LE(input, ip);
                htab[Hash(seq2 & 0xFFFFFFu)] = ip++;
                seq2 >>= 8;
                htab[Hash(seq2)] = ip++;
                anchor = ip;
            }

            op = WriteLiterals(input, anchor, length - anchor, output, op);
            byte[] res = new byte[op];
            Buffer.BlockCopy(output, 0, res, 0, op);
            return res;
        }

        public static byte[] Decompress(byte[] input, int offset, int length, int maxout) {
            if (maxout == 0) return new byte[0];
            byte[] output = new byte[maxout];
            int level = (input[offset] >> 5) + 1;
            int actual;
            if (level == 1) actual = Decompress1(input, offset, length, output, maxout);
            else if (level == 2) actual = Decompress2(input, offset, length, output, maxout);
            else throw new Exception("Unsupported FastLZ level: " + level);

            if (actual != maxout)
                throw new Exception("FastLZ decompress size mismatch: got " + actual + ", expected " + maxout);
            return output;
        }

        static int Decompress1(byte[] input, int offset, int length, byte[] output, int maxout) {
            int ip = offset;
            int ip_limit = offset + length;
            int ip_bound = ip_limit - 2;
            int op = 0;
            uint ctrl = (uint)(input[ip++] & 31);
            while (true) {
                if (ctrl >= 32) {
                    int len = (int)((ctrl >> 5) - 1);
                    int ofs = (int)((ctrl & 31) << 8);
                    int r = op - ofs - 1;
                    if (len == 6) {
                        if (ip > ip_bound) return 0;
                        len += input[ip++];
                    }
                    r -= input[ip++];
                    len += 3;
                    if (op + len > maxout || r < 0) return 0;
                    for (int i = 0; i < len; i++) output[op++] = output[r++];
                } else {
                    int cnt = (int)ctrl + 1;
                    if (op + cnt > maxout || ip + cnt > ip_limit) return 0;
                    Buffer.BlockCopy(input, ip, output, op, cnt);
                    ip += cnt;
                    op += cnt;
                }
                if (ip > ip_bound) break;
                ctrl = input[ip++];
            }
            return op;
        }

        static int Decompress2(byte[] input, int offset, int length, byte[] output, int maxout) {
            int ip = offset;
            int ip_limit = offset + length;
            int ip_bound = ip_limit - 2;
            int op = 0;
            uint ctrl = (uint)(input[ip++] & 31);
            while (true) {
                if (ctrl >= 32) {
                    int len = (int)((ctrl >> 5) - 1);
                    int ofs = (int)((ctrl & 31) << 8);
                    int r = op - ofs - 1;
                    byte code;
                    if (len == 6) {
                        do {
                            if (ip > ip_bound) return 0;
                            code = input[ip++];
                            len += code;
                        } while (code == 255);
                    }
                    code = input[ip++];
                    r -= code;
                    len += 3;
                    if (code == 255 && ofs == (31 << 8)) {
                        if (ip >= ip_bound) return 0;
                        ofs = (input[ip++] << 8) + input[ip++];
                        r = op - ofs - MAX_L2_DISTANCE - 1;
                    }
                    if (op + len > maxout || r < 0) return 0;
                    for (int i = 0; i < len; i++) output[op++] = output[r++];
                } else {
                    int cnt = (int)ctrl + 1;
                    if (op + cnt > maxout || ip + cnt > ip_limit) return 0;
                    Buffer.BlockCopy(input, ip, output, op, cnt);
                    ip += cnt;
                    op += cnt;
                }
                if (ip >= ip_limit) break;
                ctrl = input[ip++];
            }
            return op;
        }

        public static byte[] ReadCompressedFile(string path) {
            byte[] raw;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
                raw = new byte[fs.Length];
                int read = 0;
                while (read < raw.Length) {
                    int n = fs.Read(raw, read, raw.Length - read);
                    if (n <= 0) break;
                    read += n;
                }
            }
            if (raw.Length < 8) throw new Exception("Compressed file too short: " + path);
            int compSize = BitConverter.ToInt32(raw, 0);
            int decompSize = BitConverter.ToInt32(raw, 4);
            if (raw.Length - 8 != compSize)
                throw new Exception("Bad compressed size in " + path + ": " + (raw.Length - 8) + " != " + compSize);
            return Decompress(raw, 8, compSize, decompSize);
        }

        public static void WriteCompressedFileAtomic(string path, byte[] plain) {
            byte[] comp = CompressLevel1(plain);
            // Round-trip verify before touching target file
            byte[] check = Decompress(comp, 0, comp.Length, plain.Length);
            if (check.Length != plain.Length) throw new Exception("Compression round-trip length mismatch.");
            for (int i = 0; i < plain.Length; i++) {
                if (check[i] != plain[i]) throw new Exception("Compression round-trip byte mismatch at " + i);
            }

            string tmp = path + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None)) {
                byte[] h1 = BitConverter.GetBytes(comp.Length);
                byte[] h2 = BitConverter.GetBytes(plain.Length);
                fs.Write(h1, 0, 4);
                fs.Write(h2, 0, 4);
                fs.Write(comp, 0, comp.Length);
            }
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }
    }

    // =========================================================================
    // Big-endian binary reader/writer & world_pixel_scenes.bin model
    // =========================================================================
    class BeReader {
        byte[] buf;
        public int Pos;
        public int Length { get { return buf.Length; } }
        public BeReader(byte[] b) { buf = b; Pos = 0; }
        public byte ReadByte() { return buf[Pos++]; }
        public byte[] ReadBytes(int n) {
            if (Pos + n > buf.Length) throw new Exception("EOF reading " + n + " bytes at " + Pos);
            byte[] r = new byte[n];
            Buffer.BlockCopy(buf, Pos, r, 0, n);
            Pos += n;
            return r;
        }
        public uint ReadUInt32() {
            if (Pos + 4 > buf.Length) throw new Exception("EOF reading uint32 at " + Pos);
            uint v = ((uint)buf[Pos] << 24) | ((uint)buf[Pos + 1] << 16) | ((uint)buf[Pos + 2] << 8) | buf[Pos + 3];
            Pos += 4;
            return v;
        }
        public int ReadInt32() { return unchecked((int)ReadUInt32()); }
        public ulong ReadUInt64() { ulong hi = ReadUInt32(); ulong lo = ReadUInt32(); return (hi << 32) | lo; }
        public float ReadFloat() {
            byte[] b = new byte[4] { buf[Pos + 3], buf[Pos + 2], buf[Pos + 1], buf[Pos] };
            Pos += 4;
            return BitConverter.ToSingle(b, 0);
        }
        public string ReadString() {
            int len = (int)ReadUInt32();
            if (len < 0 || Pos + len > buf.Length) throw new Exception("Invalid string len " + len + " at " + Pos);
            string s = Encoding.UTF8.GetString(buf, Pos, len);
            Pos += len;
            return s;
        }
    }

    class BeWriter {
        MemoryStream ms = new MemoryStream();
        public void WriteByte(byte v) { ms.WriteByte(v); }
        public void WriteBytes(byte[] b) { ms.Write(b, 0, b.Length); }
        public void WriteUInt32(uint v) {
            ms.WriteByte((byte)(v >> 24));
            ms.WriteByte((byte)(v >> 16));
            ms.WriteByte((byte)(v >> 8));
            ms.WriteByte((byte)(v));
        }
        public void WriteInt32(int v) { WriteUInt32(unchecked((uint)v)); }
        public void WriteUInt64(ulong v) { WriteUInt32((uint)(v >> 32)); WriteUInt32((uint)(v & 0xFFFFFFFF)); }
        public void WriteString(string s) {
            byte[] b = Encoding.UTF8.GetBytes(s);
            WriteUInt32((uint)b.Length);
            ms.Write(b, 0, b.Length);
        }
        public byte[] ToArray() { return ms.ToArray(); }
    }

    class PixelSceneEntry {
        public int X, Y;
        public string Mat, Visual, Bg;
        public byte[] Pad;
        public string Pad2;
        public byte[] Pad3;
        public ulong[] ColorMats;

        public bool IsSpliced {
            get {
                string s = !string.IsNullOrEmpty(Bg) ? Bg : Mat;
                return (!string.IsNullOrEmpty(s) && s.StartsWith("data/biome_impl/spliced", StringComparison.OrdinalIgnoreCase))
                    || (!string.IsNullOrEmpty(Mat) && Mat.StartsWith("data/biome_impl/spliced", StringComparison.OrdinalIgnoreCase));
            }
        }

        public static PixelSceneEntry Read(BeReader r) {
            var p = new PixelSceneEntry();
            p.X = r.ReadInt32();
            p.Y = r.ReadInt32();
            p.Mat = r.ReadString();
            p.Visual = r.ReadString();
            p.Bg = r.ReadString();
            p.Pad = r.ReadBytes(6);
            p.Pad2 = r.ReadString();
            p.Pad3 = r.ReadBytes(5);
            int n = r.ReadByte();
            p.ColorMats = new ulong[n];
            for (int i = 0; i < n; i++) p.ColorMats[i] = r.ReadUInt64();
            return p;
        }

        public void Write(BeWriter w) {
            w.WriteInt32(X);
            w.WriteInt32(Y);
            w.WriteString(Mat);
            w.WriteString(Visual);
            w.WriteString(Bg);
            w.WriteBytes(Pad);
            w.WriteString(Pad2);
            w.WriteBytes(Pad3);
            w.WriteByte((byte)ColorMats.Length);
            foreach (var c in ColorMats) w.WriteUInt64(c);
        }

        public string Signature() {
            return X + "|" + Y + "|" + Mat + "|" + Visual + "|" + Bg;
        }
    }

    class PixelScenesFile {
        public uint Version;
        public uint Magic;
        public List<PixelSceneEntry> Pending = new List<PixelSceneEntry>();
        public List<PixelSceneEntry> Placed = new List<PixelSceneEntry>();
        public List<PixelSceneEntry> Backgrounds = new List<PixelSceneEntry>();

        public static PixelScenesFile Load(string path) {
            byte[] raw = FastLZ.ReadCompressedFile(path);
            var r = new BeReader(raw);
            var f = new PixelScenesFile();
            f.Version = r.ReadUInt32();
            f.Magic = r.ReadUInt32();
            if (f.Version != 3) throw new Exception("Unexpected world_pixel_scenes version: " + f.Version);
            f.Pending = ReadList(r);
            f.Placed = ReadList(r);
            f.Backgrounds = ReadList(r);
            if (r.Pos != r.Length)
                throw new Exception("world_pixel_scenes trailing bytes: pos=" + r.Pos + " len=" + r.Length);
            return f;
        }

        static List<PixelSceneEntry> ReadList(BeReader r) {
            int n = (int)r.ReadUInt32();
            var list = new List<PixelSceneEntry>(n);
            for (int i = 0; i < n; i++) list.Add(PixelSceneEntry.Read(r));
            return list;
        }

        public byte[] Serialize() {
            var w = new BeWriter();
            w.WriteUInt32(Version);
            w.WriteUInt32(Magic);
            WriteList(w, Pending);
            WriteList(w, Placed);
            WriteList(w, Backgrounds);
            return w.ToArray();
        }

        static void WriteList(BeWriter w, List<PixelSceneEntry> list) {
            w.WriteUInt32((uint)list.Count);
            foreach (var item in list) item.Write(w);
        }

        public void Save(string path) {
            byte[] plain = Serialize();
            FastLZ.WriteCompressedFileAtomic(path, plain);
        }
    }

    // =========================================================================
    // AES-128-CTR decryption for session_numbers.salakieli
    // =========================================================================
    static class Salakieli {
        static readonly byte[] Key = Encoding.ASCII.GetBytes("KnowledgeIsTheHi");
        static readonly byte[] Iv  = Encoding.ASCII.GetBytes("WhoWouldntGiveEv");

        public static string DecryptSessionNumbers(string path) {
            if (!File.Exists(path)) return "";
            byte[] data = File.ReadAllBytes(path);
            byte[] outBuf = new byte[data.Length];
            byte[] counter = new byte[16];
            Buffer.BlockCopy(Iv, 0, counter, 0, 16);

            using (var aes = new RijndaelManaged()) {
                aes.KeySize = 128;
                aes.BlockSize = 128;
                aes.Mode = CipherMode.ECB;
                aes.Padding = PaddingMode.None;
                using (var enc = aes.CreateEncryptor(Key, new byte[16])) {
                    byte[] keystream = new byte[16];
                    for (int offset = 0; offset < data.Length; offset += 16) {
                        enc.TransformBlock(counter, 0, 16, keystream, 0);
                        int blockLen = Math.Min(16, data.Length - offset);
                        for (int i = 0; i < blockLen; i++) {
                            outBuf[offset + i] = (byte)(data[offset + i] ^ keystream[i]);
                        }
                        // Increment 128-bit big-endian counter (standard AES-CTR / tiny-AES-c)
                        for (int c = 15; c >= 0; c--) {
                            if (++counter[c] != 0) break;
                        }
                    }
                }
            }
            return Encoding.UTF8.GetString(outBuf);
        }
    }

    // =========================================================================
    // Minimal JSON serializer (no System.Web.Extensions dependency needed)
    // =========================================================================
    static class JsonUtil {
        public static string Escape(string s) {
            if (s == null) return "null";
            var sb = new StringBuilder(s.Length + 2);
            sb.Append('"');
            foreach (char c in s) {
                switch (c) {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 32) sb.AppendFormat("\\u{0:x4}", (int)c);
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
            return sb.ToString();
        }

        public static string Serialize(object obj) {
            if (obj == null) return "null";
            if (obj is bool) return ((bool)obj) ? "true" : "false";
            if (obj is int || obj is long || obj is uint || obj is ulong)
                return Convert.ToString(obj, CultureInfo.InvariantCulture);
            if (obj is double || obj is float || obj is decimal)
                return Convert.ToDouble(obj).ToString("0.####", CultureInfo.InvariantCulture);
            if (obj is string) return Escape((string)obj);

            var dict = obj as IDictionary<string, object>;
            if (dict != null) {
                var parts = new List<string>();
                foreach (var kv in dict) {
                    parts.Add(Escape(kv.Key) + ":" + Serialize(kv.Value));
                }
                return "{" + string.Join(",", parts) + "}";
            }

            var enumerable = obj as System.Collections.IEnumerable;
            if (enumerable != null) {
                var parts = new List<string>();
                foreach (var item in enumerable) parts.Add(Serialize(item));
                return "[" + string.Join(",", parts) + "]";
            }

            return Escape(obj.ToString());
        }
    }

    // =========================================================================
    // Domain helpers
    // =========================================================================
    class ChunkInfo {
        public string WorldFile;
        public string AreaFile;
        public string EntitiesFile;
        public int Cx, Cy, Id, Pw;
        public long WorldBytes, AreaBytes, EntitiesBytes;
        public long TotalBytes { get { return WorldBytes + AreaBytes + EntitiesBytes; } }
    }

    class PwStats {
        public int Pw;
        public int ChunkCount;
        public int FileCount;
        public long TotalBytes;
        public long TerrainBytes;
        public long EntityBytes;
        public long AreaBytes;
        public int MinCx = int.MaxValue, MaxCx = int.MinValue;
        public int MinCy = int.MaxValue, MaxCy = int.MinValue;
        public int PendingScenes;
        public int PlacedScenes;
        public int TempleActiveCount;
        public int TempleCollapsedCount;
    }

    public class Program {
        public static string AnalyzeJson(string saveDir) {
            return JsonUtil.Serialize(AnalyzeSave(saveDir));
        }

        public static string ResetJson(string saveDir, string pwCsv, string mode, bool dryRun) {
            var pws = ParsePwList(pwCsv);
            if (pws.Count == 0) throw new Exception("未指定目标平行世界");
            return JsonUtil.Serialize(ResetWorlds(saveDir, pws, mode.ToLowerInvariant(), dryRun));
        }

        public static string VerifyJson(string beforeDir, string afterDir, string pwCsv) {
            var pws = ParsePwList(pwCsv);
            return JsonUtil.Serialize(VerifySaves(beforeDir, afterDir, pws));
        }

        public static string PerksJson(string saveDir, string noitaDir) {
            return JsonUtil.Serialize(AnalyzePerks(saveDir, noitaDir));
        }

        public static string ReducePerkJson(string saveDir, string perkId, int targetStacks, string noitaDir, bool dryRun) {
            return JsonUtil.Serialize(ReducePerk(saveDir, perkId, targetStacks, noitaDir, dryRun));
        }

        public static string ListWandsJson(string saveDir) {
            return JsonUtil.Serialize(ListWands(saveDir));
        }

        public static string UpgradeWandJson(string saveDir, string wandSelector, double manaMax, double manaCharge, int deckCapacity, double castDelaySec, double reloadTimeSec, bool enforceVanillaBounds, bool dryRun) {
            return JsonUtil.Serialize(UpgradeWand(saveDir, wandSelector,
                manaMax >= 0 ? (double?)manaMax : null,
                manaCharge >= 0 ? (double?)manaCharge : null,
                deckCapacity >= 0 ? (int?)deckCapacity : null,
                !double.IsNaN(castDelaySec) ? (double?)castDelaySec : null,
                !double.IsNaN(reloadTimeSec) ? (double?)reloadTimeSec : null,
                enforceVanillaBounds, dryRun));
        }

        public static string FindEntitiesJson(string saveDir, string category, string query, string noitaDir, int maxResults) {
            return JsonUtil.Serialize(FindEntities(saveDir, category, query, noitaDir, maxResults));
        }

        public static string ExportMapJson(string saveDir, string outHtmlPath, string outPngPath, double centerX, double centerY, int radiusChunks, string category, string query, string noitaDir, double markerX, double markerY, string markerLabel) {
            return JsonUtil.Serialize(ExportMap(saveDir, outHtmlPath, outPngPath, centerX, centerY, radiusChunks, category, query, noitaDir, markerX, markerY, markerLabel));
        }

        public static string ResetChunkJson(string saveDir, int cx, int cy, bool dryRun) {
            return JsonUtil.Serialize(ResetSingleChunk(saveDir, cx, cy, dryRun));
        }

        static readonly Regex ChunkRegex = new Regex(@"^world_(-?\d+)_(-?\d+)\.png_petri$", RegexOptions.Compiled);
        static readonly Regex TempleActiveRegex = new Regex(@"^TEMPLE_ACTIVE_(-?\d+)_(-?\d+)$", RegexOptions.Compiled);
        static readonly Regex TempleCollapsedRegex = new Regex(@"^TEMPLE_COLLAPSED_(-?\d+)_(-?\d+)$", RegexOptions.Compiled);

        static int GetWorldWidthChunks(int ngPlus) { return ngPlus > 0 ? 64 : 70; }
        static int GetPwFromChunkX(int cx, int ngPlus) {
            int w = GetWorldWidthChunks(ngPlus);
            int half = w / 2;
            return (int)Math.Floor((cx + (double)half) / w);
        }
        static int GetPwFromPixelX(double x, int ngPlus) {
            double wPx = GetWorldWidthChunks(ngPlus) * 512.0;
            return (int)Math.Floor((x + wPx / 2.0) / wPx);
        }

        static string FormatPwLabel(int pw) {
            if (pw == 0) return "Main";
            return pw > 0 ? ("East" + pw.ToString("D2")) : ("West" + Math.Abs(pw).ToString("D2"));
        }

        static string ComputeSha256(string path) {
            if (!File.Exists(path)) return "";
            using (var sha = SHA256.Create())
            using (var fs = File.OpenRead(path)) {
                byte[] h = sha.ComputeHash(fs);
                return BitConverter.ToString(h).Replace("-", "").ToLowerInvariant();
            }
        }

        static void ReadStreamInfoHeader(string worldDir, out uint seed, out uint frames, out float secs, out int bgCount) {
            seed = 0; frames = 0; secs = 0; bgCount = 0;
            string p = Path.Combine(worldDir, ".stream_info");
            if (!File.Exists(p)) return;
            byte[] raw = FastLZ.ReadCompressedFile(p);
            var r = new BeReader(raw);
            uint ver = r.ReadUInt32();
            seed = r.ReadUInt32();
            frames = r.ReadUInt32();
            secs = r.ReadFloat();
            r.ReadUInt64();
            bgCount = (int)r.ReadUInt32();
        }

        static int DetectNgPlus(string saveDir, XmlDocument wsDoc) {
            // 1. Check session_numbers.salakieli
            try {
                string sn = Salakieli.DecryptSessionNumbers(Path.Combine(saveDir, "session_numbers.salakieli"));
                var m = Regex.Match(sn, @"NEW_GAME_PLUS_COUNT\s*=\s*(\d+)");
                if (m.Success) return int.Parse(m.Groups[1].Value);
            } catch {}

            // 2. Fallback to world_state.xml lua_globals
            if (wsDoc != null) {
                var nodes = wsDoc.SelectNodes("//WorldStateComponent/lua_globals/E");
                if (nodes != null) {
                    foreach (XmlNode n in nodes) {
                        var k = n.Attributes["key"];
                        var v = n.Attributes["value"];
                        if (k != null && v != null && k.Value == "NEW_GAME_PLUS_COUNT") {
                            int val;
                            if (int.TryParse(v.Value, out val)) return val;
                        }
                    }
                }
            }
            return 0;
        }

        static List<ChunkInfo> ScanChunks(string worldDir, int ngPlus) {
            var list = new List<ChunkInfo>();
            if (!Directory.Exists(worldDir)) return list;
            foreach (var wf in Directory.GetFiles(worldDir, "world_*.png_petri")) {
                string name = Path.GetFileName(wf);
                var m = ChunkRegex.Match(name);
                if (!m.Success) continue;
                int px = int.Parse(m.Groups[1].Value);
                int py = int.Parse(m.Groups[2].Value);
                int cx = px / 512;
                int cy = py / 512;
                int id = cy * 2000 + cx;
                string af = Path.Combine(worldDir, "area_" + id + ".bin");
                string ef = Path.Combine(worldDir, "entities_" + id + ".bin");
                var ci = new ChunkInfo {
                    WorldFile = wf,
                    AreaFile = File.Exists(af) ? af : null,
                    EntitiesFile = File.Exists(ef) ? ef : null,
                    Cx = cx,
                    Cy = cy,
                    Id = id,
                    Pw = GetPwFromChunkX(cx, ngPlus),
                    WorldBytes = new FileInfo(wf).Length,
                    AreaBytes = File.Exists(af) ? new FileInfo(af).Length : 0,
                    EntitiesBytes = File.Exists(ef) ? new FileInfo(ef).Length : 0
                };
                list.Add(ci);
            }
            return list;
        }

        static Dictionary<string, object> AnalyzeSave(string saveDir) {
            string worldDir = Path.Combine(saveDir, "world");
            string playerPath = Path.Combine(saveDir, "player.xml");
            string wsPath = Path.Combine(saveDir, "world_state.xml");
            string psPath = Path.Combine(worldDir, "world_pixel_scenes.bin");

            var wsDoc = new XmlDocument();
            if (File.Exists(wsPath)) wsDoc.Load(wsPath);

            var playerDoc = new XmlDocument();
            if (File.Exists(playerPath)) playerDoc.Load(playerPath);

            uint seed, frames;
            float secs;
            int streamBgCount;
            ReadStreamInfoHeader(worldDir, out seed, out frames, out secs, out streamBgCount);
            int ngPlus = DetectNgPlus(saveDir, wsDoc);
            int worldWidthChunks = GetWorldWidthChunks(ngPlus);

            // Total save size & files
            long totalSaveBytes = 0;
            int totalSaveFiles = 0;
            foreach (var f in Directory.GetFiles(saveDir, "*", SearchOption.AllDirectories)) {
                totalSaveFiles++;
                totalSaveBytes += new FileInfo(f).Length;
            }

            // Player info
            double playerX = 0, playerY = 0, hp = 0, maxHp = 0;
            long money = 0, moneySpent = 0;
            int wandCount = 0;
            var wands = new List<object>();

            if (playerDoc.DocumentElement != null) {
                var tr = playerDoc.SelectSingleNode("/Entity/_Transform");
                if (tr != null && tr.Attributes != null) {
                    if (tr.Attributes["position.x"] != null)
                        double.TryParse(tr.Attributes["position.x"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out playerX);
                    if (tr.Attributes["position.y"] != null)
                        double.TryParse(tr.Attributes["position.y"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out playerY);
                }
                var dmg = playerDoc.SelectSingleNode("/Entity/DamageModelComponent");
                if (dmg != null && dmg.Attributes != null) {
                    if (dmg.Attributes["hp"] != null)
                        double.TryParse(dmg.Attributes["hp"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out hp);
                    if (dmg.Attributes["max_hp"] != null)
                        double.TryParse(dmg.Attributes["max_hp"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out maxHp);
                }
                var wal = playerDoc.SelectSingleNode("/Entity/WalletComponent");
                if (wal != null && wal.Attributes != null) {
                    if (wal.Attributes["money"] != null) long.TryParse(wal.Attributes["money"].Value, out money);
                    if (wal.Attributes["money_spent"] != null) long.TryParse(wal.Attributes["money_spent"].Value, out moneySpent);
                }

                // Extract wands inside inventory_quick
                var invQuick = playerDoc.SelectSingleNode("/Entity/Entity[@name='inventory_quick']");
                if (invQuick != null) {
                    foreach (XmlNode child in invQuick.ChildNodes) {
                        if (child.Name != "Entity") continue;
                        var ab = child.SelectSingleNode("AbilityComponent[@use_gun_script='1']");
                        if (ab == null) continue;
                        wandCount++;
                        string uiName = ab.Attributes["ui_name"] != null ? ab.Attributes["ui_name"].Value : "Wand";
                        var spells = new List<string>();
                        foreach (XmlNode sNode in child.SelectNodes("Entity/ItemActionComponent")) {
                            if (sNode.Attributes["action_id"] != null)
                                spells.Add(sNode.Attributes["action_id"].Value);
                        }
                        wands.Add(new Dictionary<string, object> {
                            { "name", uiName },
                            { "spellCount", spells.Count },
                            { "spells", spells }
                        });
                    }
                }
            }

            int playerPw = GetPwFromPixelX(playerX, ngPlus);

            // World state globals & perks
            int rerollCount = -1;
            int perkCountAttr = -1;
            int hmVisits = 0, hmDepth = 0;
            int orbsFound = 0, fungalShifts = 0;
            var perks = new Dictionary<string, object>();
            var pwMap = new Dictionary<int, PwStats>();
            Func<int, PwStats> getPwStats = (int pw) => {
                PwStats s;
                if (!pwMap.TryGetValue(pw, out s)) {
                    s = new PwStats { Pw = pw };
                    pwMap[pw] = s;
                }
                return s;
            };

            int totalTempleActive = 0, totalTempleCollapsed = 0;
            if (wsDoc.DocumentElement != null) {
                var orbsNode = wsDoc.SelectSingleNode("//WorldStateComponent/orbs_found_thisrun");
                if (orbsNode != null) orbsFound = orbsNode.ChildNodes.Count;
                var cmNode = wsDoc.SelectSingleNode("//WorldStateComponent/changed_materials");
                if (cmNode != null) fungalShifts = cmNode.ChildNodes.Count / 2;

                var globals = wsDoc.SelectNodes("//WorldStateComponent/lua_globals/E");
                if (globals != null) {
                    foreach (XmlNode n in globals) {
                        string k = n.Attributes["key"] != null ? n.Attributes["key"].Value : "";
                        string v = n.Attributes["value"] != null ? n.Attributes["value"].Value : "";
                        if (k == "TEMPLE_PERK_REROLL_COUNT") int.TryParse(v, out rerollCount);
                        else if (k == "TEMPLE_PERK_COUNT") int.TryParse(v, out perkCountAttr);
                        else if (k == "HOLY_MOUNTAIN_VISITS") int.TryParse(v, out hmVisits);
                        else if (k == "HOLY_MOUNTAIN_DEPTH") int.TryParse(v, out hmDepth);
                        else if (k.StartsWith("PERK_PICKED_") && k.EndsWith("_PICKUP_COUNT")) {
                            string perkId = k.Substring("PERK_PICKED_".Length, k.Length - "PERK_PICKED_".Length - "_PICKUP_COUNT".Length);
                            int cnt;
                            if (int.TryParse(v, out cnt) && cnt > 0) perks[perkId] = cnt;
                        } else {
                            var ma = TempleActiveRegex.Match(k);
                            if (ma.Success) {
                                totalTempleActive++;
                                int tx = int.Parse(ma.Groups[1].Value);
                                getPwStats(GetPwFromPixelX(tx, ngPlus)).TempleActiveCount++;
                            } else {
                                var mc = TempleCollapsedRegex.Match(k);
                                if (mc.Success) {
                                    totalTempleCollapsed++;
                                    int tpw = int.Parse(mc.Groups[1].Value);
                                    getPwStats(tpw).TempleCollapsedCount++;
                                }
                            }
                        }
                    }
                }
            }

            // Chunks
            var chunks = ScanChunks(worldDir, ngPlus);
            foreach (var c in chunks) {
                var st = getPwStats(c.Pw);
                st.ChunkCount++;
                st.FileCount += 1 + (c.AreaFile != null ? 1 : 0) + (c.EntitiesFile != null ? 1 : 0);
                st.TotalBytes += c.TotalBytes;
                st.TerrainBytes += c.WorldBytes;
                st.AreaBytes += c.AreaBytes;
                st.EntityBytes += c.EntitiesBytes;
                if (c.Cx < st.MinCx) st.MinCx = c.Cx;
                if (c.Cx > st.MaxCx) st.MaxCx = c.Cx;
                if (c.Cy < st.MinCy) st.MinCy = c.Cy;
                if (c.Cy > st.MaxCy) st.MaxCy = c.Cy;
            }

            // Pixel scenes
            int psPendingTotal = 0, psPlacedTotal = 0, psBgTotal = 0;
            if (File.Exists(psPath)) {
                var ps = PixelScenesFile.Load(psPath);
                psPendingTotal = ps.Pending.Count;
                psPlacedTotal = ps.Placed.Count;
                psBgTotal = ps.Backgrounds.Count;
                foreach (var e in ps.Pending) getPwStats(GetPwFromPixelX(e.X, ngPlus)).PendingScenes++;
                foreach (var e in ps.Placed) getPwStats(GetPwFromPixelX(e.X, ngPlus)).PlacedScenes++;
            }

            var pwList = new List<object>();
            var eastPws = new List<int>();
            var westPws = new List<int>();
            foreach (var st in pwMap.Values.OrderBy(x => x.Pw)) {
                if (st.ChunkCount > 0 && st.Pw > 0) eastPws.Add(st.Pw);
                if (st.ChunkCount > 0 && st.Pw < 0) westPws.Add(st.Pw);
                pwList.Add(new Dictionary<string, object> {
                    { "pw", st.Pw },
                    { "label", FormatPwLabel(st.Pw) },
                    { "chunks", st.ChunkCount },
                    { "files", st.FileCount },
                    { "sizeMB", Math.Round(st.TotalBytes / 1048576.0, 2) },
                    { "terrainMB", Math.Round(st.TerrainBytes / 1048576.0, 2) },
                    { "entityMB", Math.Round(st.EntityBytes / 1048576.0, 2) },
                    { "minCx", st.ChunkCount > 0 ? st.MinCx : 0 },
                    { "maxCx", st.ChunkCount > 0 ? st.MaxCx : 0 },
                    { "minCy", st.ChunkCount > 0 ? st.MinCy : 0 },
                    { "maxCy", st.ChunkCount > 0 ? st.MaxCy : 0 },
                    { "pendingScenes", st.PendingScenes },
                    { "placedScenes", st.PlacedScenes },
                    { "templeActive", st.TempleActiveCount },
                    { "templeCollapsed", st.TempleCollapsedCount }
                });
            }

            return new Dictionary<string, object> {
                { "saveDir", saveDir },
                { "totalFiles", totalSaveFiles },
                { "totalSizeMB", Math.Round(totalSaveBytes / 1048576.0, 2) },
                { "worldSeed", seed },
                { "ngPlus", ngPlus },
                { "worldWidthChunks", worldWidthChunks },
                { "worldWidthPixels", worldWidthChunks * 512 },
                { "playtimeHours", Math.Round(secs / 3600.0, 2) },
                { "streamInfoBgCount", streamBgCount },
                { "player", new Dictionary<string, object> {
                    { "x", Math.Round(playerX, 2) },
                    { "y", Math.Round(playerY, 2) },
                    { "pw", playerPw },
                    { "pwLabel", FormatPwLabel(playerPw) },
                    { "hpRaw", Math.Round(hp, 2) },
                    { "maxHpRaw", Math.Round(maxHp, 2) },
                    { "hpDisplay", Math.Round(hp * 25.0, 1) },
                    { "maxHpDisplay", Math.Round(maxHp * 25.0, 1) },
                    { "money", money },
                    { "moneySpent", moneySpent },
                    { "wandCount", wandCount },
                    { "wands", wands }
                }},
                { "globals", new Dictionary<string, object> {
                    { "TEMPLE_PERK_REROLL_COUNT", rerollCount },
                    { "TEMPLE_PERK_COUNT", perkCountAttr },
                    { "HOLY_MOUNTAIN_VISITS", hmVisits },
                    { "HOLY_MOUNTAIN_DEPTH", hmDepth },
                    { "orbsFound", orbsFound },
                    { "fungalShifts", fungalShifts },
                    { "templeActiveTotal", totalTempleActive },
                    { "templeCollapsedTotal", totalTempleCollapsed }
                }},
                { "perks", perks },
                { "pixelScenes", new Dictionary<string, object> {
                    { "pending", psPendingTotal },
                    { "placed", psPlacedTotal },
                    { "backgrounds", psBgTotal }
                }},
                { "totalChunks", chunks.Count },
                { "exploredEastPWs", eastPws },
                { "exploredWestPWs", westPws },
                { "parallelWorlds", pwList }
            };
        }

        static Dictionary<string, object> ResetWorlds(string saveDir, HashSet<int> targetPws, string mode, bool dryRun) {
            if (targetPws.Contains(0))
                throw new Exception("安全拦截：禁止重置主世界 (PW=0)。");

            string worldDir = Path.Combine(saveDir, "world");
            string playerPath = Path.Combine(saveDir, "player.xml");
            string wsPath = Path.Combine(saveDir, "world_state.xml");
            string psPath = Path.Combine(worldDir, "world_pixel_scenes.bin");

            var wsDoc = new XmlDocument();
            wsDoc.PreserveWhitespace = true;
            wsDoc.Load(wsPath);

            var playerDoc = new XmlDocument();
            playerDoc.Load(playerPath);

            int ngPlus = DetectNgPlus(saveDir, wsDoc);
            double playerX = 0, playerY = 0;
            var tr = playerDoc.SelectSingleNode("/Entity/_Transform");
            if (tr != null && tr.Attributes != null) {
                double.TryParse(tr.Attributes["position.x"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out playerX);
                double.TryParse(tr.Attributes["position.y"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out playerY);
            }
            int playerPw = GetPwFromPixelX(playerX, ngPlus);
            if (targetPws.Contains(playerPw)) {
                throw new Exception(string.Format(
                    "安全拦截：玩家当前位于 {0} (PW={1}, x={2:F1}, y={3:F1})，该区域在待重置范围内！请先在游戏中返回主世界或非目标平行世界并「保存并退出」。",
                    FormatPwLabel(playerPw), playerPw, playerX, playerY));
            }

            // 1. Identify chunks to delete
            var allChunks = ScanChunks(worldDir, ngPlus);
            var delChunks = allChunks.Where(c => targetPws.Contains(c.Pw)).ToList();
            long bytesToFree = 0;
            int filesToDelete = 0;
            var perPwDelete = new Dictionary<int, int>();
            var perPwBytes = new Dictionary<int, long>();

            foreach (var c in delChunks) {
                int fc = 1 + (c.AreaFile != null ? 1 : 0) + (c.EntitiesFile != null ? 1 : 0);
                filesToDelete += fc;
                bytesToFree += c.TotalBytes;
                if (!perPwDelete.ContainsKey(c.Pw)) { perPwDelete[c.Pw] = 0; perPwBytes[c.Pw] = 0; }
                perPwDelete[c.Pw]++;
                perPwBytes[c.Pw] += c.TotalBytes;
            }

            // 2. Analyze pixel scenes changes (full mode only)
            int psPendingRemoved = 0, psPlacedRemoved = 0, psPlacedMovedToPending = 0, psBgRemoved = 0;
            PixelScenesFile psFile = null;
            if (mode == "full" && File.Exists(psPath)) {
                psFile = PixelScenesFile.Load(psPath);
                var newPending = new List<PixelSceneEntry>();
                var newPlaced = new List<PixelSceneEntry>();
                var newBg = new List<PixelSceneEntry>();

                foreach (var e in psFile.Pending) {
                    int pw = GetPwFromPixelX(e.X, ngPlus);
                    if (targetPws.Contains(pw) && !e.IsSpliced) {
                        psPendingRemoved++;
                    } else {
                        newPending.Add(e);
                    }
                }
                foreach (var e in psFile.Placed) {
                    int pw = GetPwFromPixelX(e.X, ngPlus);
                    if (targetPws.Contains(pw)) {
                        if (e.IsSpliced) {
                            newPending.Add(e);
                            psPlacedMovedToPending++;
                        } else {
                            psPlacedRemoved++;
                        }
                    } else {
                        newPlaced.Add(e);
                    }
                }
                foreach (var e in psFile.Backgrounds) {
                    int pw = GetPwFromPixelX(e.X, ngPlus);
                    if (targetPws.Contains(pw)) psBgRemoved++;
                    else newBg.Add(e);
                }
                psFile.Pending = newPending;
                psFile.Placed = newPlaced;
                psFile.Backgrounds = newBg;
            }

            // 3. Analyze world_state.xml changes (full mode only)
            var removedGlobals = new List<string>();
            var nodesToRemove = new List<XmlNode>();
            if (mode == "full") {
                var globals = wsDoc.SelectNodes("//WorldStateComponent/lua_globals/E");
                if (globals != null) {
                    foreach (XmlNode n in globals) {
                        string k = n.Attributes["key"] != null ? n.Attributes["key"].Value : "";
                        var ma = TempleActiveRegex.Match(k);
                        if (ma.Success) {
                            int tx = int.Parse(ma.Groups[1].Value);
                            if (targetPws.Contains(GetPwFromPixelX(tx, ngPlus))) {
                                removedGlobals.Add(k);
                                nodesToRemove.Add(n);
                            }
                            continue;
                        }
                        var mc = TempleCollapsedRegex.Match(k);
                        if (mc.Success) {
                            int tpw = int.Parse(mc.Groups[1].Value);
                            if (targetPws.Contains(tpw)) {
                                removedGlobals.Add(k);
                                nodesToRemove.Add(n);
                            }
                        }
                    }
                }
            }

            // 4. Stale autosave snapshots in world/
            var autosaveFiles = new[] { ".autosave_world_pixel_scenes", ".autosave_player", ".autosave_world_state" }
                .Select(fn => Path.Combine(worldDir, fn))
                .Where(File.Exists)
                .ToList();

            if (!dryRun) {
                foreach (var c in delChunks) {
                    if (File.Exists(c.WorldFile)) File.Delete(c.WorldFile);
                    if (c.AreaFile != null && File.Exists(c.AreaFile)) File.Delete(c.AreaFile);
                    if (c.EntitiesFile != null && File.Exists(c.EntitiesFile)) File.Delete(c.EntitiesFile);
                }

                if (mode == "full") {
                    if (psFile != null) {
                        psFile.Save(psPath);
                    }
                    if (nodesToRemove.Count > 0) {
                        foreach (var n in nodesToRemove) {
                            if (n.ParentNode != null) {
                                // Also remove trailing whitespace node if present to keep XML tidy
                                if (n.NextSibling != null && n.NextSibling.NodeType == XmlNodeType.Whitespace) {
                                    n.ParentNode.RemoveChild(n.NextSibling);
                                }
                                n.ParentNode.RemoveChild(n);
                            }
                        }
                        string tmpWs = wsPath + ".tmp";
                        using (var xw = new XmlTextWriter(tmpWs, new UTF8Encoding(false))) {
                            wsDoc.Save(xw);
                        }
                        File.Delete(wsPath);
                        File.Move(tmpWs, wsPath);
                    }
                    foreach (var af in autosaveFiles) {
                        File.Delete(af);
                    }
                }
            }

            var breakdown = new List<object>();
            foreach (var pw in targetPws.OrderBy(x => x)) {
                breakdown.Add(new Dictionary<string, object> {
                    { "pw", pw },
                    { "label", FormatPwLabel(pw) },
                    { "chunks", perPwDelete.ContainsKey(pw) ? perPwDelete[pw] : 0 },
                    { "sizeMB", perPwBytes.ContainsKey(pw) ? Math.Round(perPwBytes[pw] / 1048576.0, 2) : 0.0 }
                });
            }

            return new Dictionary<string, object> {
                { "dryRun", dryRun },
                { "mode", mode },
                { "saveDir", saveDir },
                { "ngPlus", ngPlus },
                { "playerPw", playerPw },
                { "playerPwLabel", FormatPwLabel(playerPw) },
                { "targetPWs", targetPws.OrderBy(x => x).ToList() },
                { "chunksDeleted", delChunks.Count },
                { "filesDeleted", filesToDelete + (mode == "full" ? autosaveFiles.Count : 0) },
                { "estimatedFreedMB", Math.Round(bytesToFree / 1048576.0, 2) },
                { "pixelScenes", new Dictionary<string, object> {
                    { "pendingRemoved", psPendingRemoved },
                    { "placedRemoved", psPlacedRemoved },
                    { "placedMovedToPendingSpliced", psPlacedMovedToPending },
                    { "backgroundsRemoved", psBgRemoved }
                }},
                { "worldStateGlobalsRemovedCount", removedGlobals.Count },
                { "worldStateGlobalsRemoved", removedGlobals },
                { "autosaveSnapshotsCleared", mode == "full" ? autosaveFiles.Select(Path.GetFileName).ToList() : new List<string>() },
                { "perPwBreakdown", breakdown }
            };
        }

        static Dictionary<string, object> VerifySaves(string beforeDir, string afterDir, HashSet<int> targetPws) {
            var checks = new List<object>();
            bool allPassed = true;
            Action<string, bool, string> addCheck = (name, ok, detail) => {
                if (!ok) allPassed = false;
                checks.Add(new Dictionary<string, object> {
                    { "name", name }, { "passed", ok }, { "detail", detail }
                });
            };

            // 1. player.xml SHA256 exact match
            string pBefore = ComputeSha256(Path.Combine(beforeDir, "player.xml"));
            string pAfter  = ComputeSha256(Path.Combine(afterDir, "player.xml"));
            addCheck("player.xml 逐字节一致", pBefore == pAfter && pBefore != "", "SHA256=" + pAfter.Substring(0, Math.Min(16, pAfter.Length)));

            // 2. session_numbers.salakieli exact match
            string snBefore = ComputeSha256(Path.Combine(beforeDir, "session_numbers.salakieli"));
            string snAfter  = ComputeSha256(Path.Combine(afterDir, "session_numbers.salakieli"));
            addCheck("session_numbers.salakieli 逐字节一致", snBefore == snAfter, "SHA256=" + snAfter.Substring(0, Math.Min(16, snAfter.Length)));

            // 3. .stream_info exact match & seed/ngPlus
            uint seedB, seedA, frB, frA; float secB, secA; int bgB, bgA;
            ReadStreamInfoHeader(Path.Combine(beforeDir, "world"), out seedB, out frB, out secB, out bgB);
            ReadStreamInfoHeader(Path.Combine(afterDir, "world"), out seedA, out frA, out secA, out bgA);
            addCheck("世界种子保持不变", seedB == seedA && seedA != 0, "Seed=" + seedA);

            var wsB = new XmlDocument(); wsB.Load(Path.Combine(beforeDir, "world_state.xml"));
            var wsA = new XmlDocument(); wsA.Load(Path.Combine(afterDir, "world_state.xml"));
            int ngB = DetectNgPlus(beforeDir, wsB);
            int ngA = DetectNgPlus(afterDir, wsA);
            addCheck("NG+ 层数保持不变", ngB == ngA, "NG+=" + ngA);

            // 4. world_state.xml structured comparison
            Func<XmlDocument, Dictionary<string, string>> getGlobals = (doc) => {
                var d = new Dictionary<string, string>();
                var nodes = doc.SelectNodes("//WorldStateComponent/lua_globals/E");
                if (nodes != null) {
                    foreach (XmlNode n in nodes) {
                        d[n.Attributes["key"].Value] = n.Attributes["value"].Value;
                    }
                }
                return d;
            };
            var gB = getGlobals(wsB);
            var gA = getGlobals(wsA);

            string rerollB = gB.ContainsKey("TEMPLE_PERK_REROLL_COUNT") ? gB["TEMPLE_PERK_REROLL_COUNT"] : "MISSING";
            string rerollA = gA.ContainsKey("TEMPLE_PERK_REROLL_COUNT") ? gA["TEMPLE_PERK_REROLL_COUNT"] : "MISSING";
            addCheck("TEMPLE_PERK_REROLL_COUNT 保持不变", rerollB == rerollA && rerollA != "MISSING", "Value=" + rerollA);

            var unexpectedDiffs = new List<string>();
            foreach (var kv in gB) {
                if (!gA.ContainsKey(kv.Key)) {
                    // Must be a target PW temple key
                    bool allowed = false;
                    var ma = TempleActiveRegex.Match(kv.Key);
                    if (ma.Success && targetPws.Contains(GetPwFromPixelX(int.Parse(ma.Groups[1].Value), ngB))) allowed = true;
                    var mc = TempleCollapsedRegex.Match(kv.Key);
                    if (mc.Success && targetPws.Contains(int.Parse(mc.Groups[1].Value))) allowed = true;
                    if (!allowed) unexpectedDiffs.Add("REMOVED:" + kv.Key);
                } else if (gA[kv.Key] != kv.Value) {
                    unexpectedDiffs.Add("CHANGED:" + kv.Key + "(" + kv.Value + "->" + gA[kv.Key] + ")");
                }
            }
            foreach (var kv in gA) {
                if (!gB.ContainsKey(kv.Key)) unexpectedDiffs.Add("ADDED:" + kv.Key);
            }
            addCheck("world_state.xml 全局变量无意外修改", unexpectedDiffs.Count == 0,
                unexpectedDiffs.Count == 0
                    ? string.Format("共 {0} 项保留，{1} 项目标区域圣山标记已清理", gA.Count, gB.Count - gA.Count)
                    : string.Join("; ", unexpectedDiffs));

            // Flags & attributes check
            var flagsB = wsB.SelectNodes("//WorldStateComponent/flags/string").Cast<XmlNode>().Select(n => n.InnerText.Trim()).ToList();
            var flagsA = wsA.SelectNodes("//WorldStateComponent/flags/string").Cast<XmlNode>().Select(n => n.InnerText.Trim()).ToList();
            addCheck("world_state.xml flags 完全一致", flagsB.SequenceEqual(flagsA), "FlagsCount=" + flagsA.Count);

            // 5. Non-target chunks intact & target chunks removed
            var chunksB = ScanChunks(Path.Combine(beforeDir, "world"), ngB);
            var chunksA = ScanChunks(Path.Combine(afterDir, "world"), ngA);
            var nonTargetB = new HashSet<string>(chunksB.Where(c => !targetPws.Contains(c.Pw)).Select(c => Path.GetFileName(c.WorldFile)));
            var nonTargetA = new HashSet<string>(chunksA.Where(c => !targetPws.Contains(c.Pw)).Select(c => Path.GetFileName(c.WorldFile)));
            int targetRemaining = chunksA.Count(c => targetPws.Contains(c.Pw));

            addCheck("主世界与非目标平行世界区块 100% 保留", nonTargetB.SetEquals(nonTargetA), "NonTargetChunks=" + nonTargetA.Count);
            addCheck("目标平行世界区块已完全清除", targetRemaining == 0, "TargetRemaining=" + targetRemaining);

            // 6. world_pixel_scenes.bin parseable & non-target entries intact
            var psB = PixelScenesFile.Load(Path.Combine(beforeDir, "world", "world_pixel_scenes.bin"));
            var psA = PixelScenesFile.Load(Path.Combine(afterDir, "world", "world_pixel_scenes.bin"));
            var nonTargetPlacedB = psB.Placed.Where(e => !targetPws.Contains(GetPwFromPixelX(e.X, ngB))).Select(e => e.Signature()).ToList();
            var nonTargetPlacedA = psA.Placed.Where(e => !targetPws.Contains(GetPwFromPixelX(e.X, ngA))).Select(e => e.Signature()).ToList();
            addCheck("world_pixel_scenes.bin 可完整解析且非目标区无损", nonTargetPlacedB.SequenceEqual(nonTargetPlacedA),
                string.Format("Pending: {0}->{1}, Placed: {2}->{3}", psB.Pending.Count, psA.Pending.Count, psB.Placed.Count, psA.Placed.Count));

            // 7. Summary stats comparison
            var beforeAna = AnalyzeSave(beforeDir);
            var afterAna = AnalyzeSave(afterDir);

            return new Dictionary<string, object> {
                { "allPassed", allPassed },
                { "checks", checks },
                { "beforeSummary", new Dictionary<string, object> {
                    { "totalFiles", beforeAna["totalFiles"] },
                    { "totalSizeMB", beforeAna["totalSizeMB"] },
                    { "totalChunks", beforeAna["totalChunks"] },
                    { "pixelScenes", beforeAna["pixelScenes"] }
                }},
                { "afterSummary", new Dictionary<string, object> {
                    { "totalFiles", afterAna["totalFiles"] },
                    { "totalSizeMB", afterAna["totalSizeMB"] },
                    { "totalChunks", afterAna["totalChunks"] },
                    { "pixelScenes", afterAna["pixelScenes"] }
                }}
            };
        }

        // =====================================================================
        // Perk Statistics: data.wak (perk_list.lua) + common.csv + player/world
        // =====================================================================
        class PerkDef {
            public string Id;
            public string UiNameKey;
            public string NameZh;
            public string NameEn;
            public string StackableRaw;
            public bool IsStackable;
            public int? StackableMax;
            public int? MaxInPool;
            public bool StackableIsRare;
            public bool OneOffEffect;
            public string GameEffect;
            public string GameEffect2;
        }

        class PerkRule {
            public int? MechCap;
            public string MechCapText;
            public bool NoGainOnRepeat;
            public int? RiskThreshold;
            public string RiskNote;
        }

        static XmlDocument LoadXmlShared(string path) {
            var doc = new XmlDocument();
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var sr = new StreamReader(fs, Encoding.UTF8)) {
                doc.Load(sr);
            }
            return doc;
        }

        static string FindNoitaInstallDir(string overrideDir) {
            if (!string.IsNullOrEmpty(overrideDir) && Directory.Exists(overrideDir)) return overrideDir;
            var candidates = new List<string>();
            try {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam")) {
                    if (key != null) {
                        string sp = key.GetValue("SteamPath") as string;
                        if (!string.IsNullOrEmpty(sp)) {
                            sp = sp.Replace('/', '\\');
                            candidates.Add(Path.Combine(sp, @"steamapps\common\Noita"));
                            string vdf = Path.Combine(sp, @"steamapps\libraryfolders.vdf");
                            if (File.Exists(vdf)) {
                                string txt = File.ReadAllText(vdf, Encoding.UTF8);
                                foreach (Match m in Regex.Matches(txt, "\"path\"\\s+\"([^\"]+)\"")) {
                                    string lib = m.Groups[1].Value.Replace("\\\\", "\\");
                                    candidates.Add(Path.Combine(lib, @"steamapps\common\Noita"));
                                }
                            }
                        }
                    }
                }
            } catch {}

            string[] fallbacks = {
                @"C:\Program Files (x86)\Steam\steamapps\common\Noita",
                @"C:\Program Files\Steam\steamapps\common\Noita",
                @"D:\SteamLibrary\steamapps\common\Noita"
            };
            candidates.AddRange(fallbacks);
            foreach (var c in candidates.Distinct(StringComparer.OrdinalIgnoreCase)) {
                if (File.Exists(Path.Combine(c, @"data\data.wak"))) return c;
            }
            return "";
        }

        static string ReadFileFromWak(string wakPath, string internalPath) {
            if (!File.Exists(wakPath)) return "";
            using (var fs = new FileStream(wakPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var br = new BinaryReader(fs)) {
                br.ReadUInt32(); // v0
                uint numFiles = br.ReadUInt32();
                br.ReadUInt32(); // tocSize
                br.ReadUInt32(); // v3
                for (uint i = 0; i < numFiles; i++) {
                    uint off = br.ReadUInt32();
                    uint sz = br.ReadUInt32();
                    uint plen = br.ReadUInt32();
                    byte[] pb = br.ReadBytes((int)plen);
                    string p = Encoding.UTF8.GetString(pb);
                    if (string.Equals(p, internalPath, StringComparison.OrdinalIgnoreCase)) {
                        fs.Position = off;
                        byte[] data = br.ReadBytes((int)sz);
                        return Encoding.UTF8.GetString(data);
                    }
                }
            }
            return "";
        }

        static List<string> ParseCsvLine(string line) {
            var cols = new List<string>();
            var sb = new StringBuilder();
            bool inQuotes = false;
            for (int i = 0; i < line.Length; i++) {
                char c = line[i];
                if (inQuotes) {
                    if (c == '"') {
                        if (i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                        else inQuotes = false;
                    } else sb.Append(c);
                } else {
                    if (c == '"') inQuotes = true;
                    else if (c == ',') { cols.Add(sb.ToString()); sb.Length = 0; }
                    else sb.Append(c);
                }
            }
            cols.Add(sb.ToString());
            return cols;
        }

        static void LoadTranslations(string csvPath, out Dictionary<string, string> zhMap, out Dictionary<string, string> enMap) {
            zhMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            enMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!File.Exists(csvPath)) return;

            using (var fs = new FileStream(csvPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var sr = new StreamReader(fs, Encoding.UTF8)) {
                string headerLine = sr.ReadLine();
                if (headerLine == null) return;
                var hdr = ParseCsvLine(headerLine);
                int idxEn = hdr.FindIndex(h => h.Trim().Equals("en", StringComparison.OrdinalIgnoreCase));
                int idxZh = hdr.FindIndex(h => h.Trim().Equals("zh-cn", StringComparison.OrdinalIgnoreCase));
                if (idxEn < 0) idxEn = 1;
                if (idxZh < 0) idxZh = 9;

                string line;
                while ((line = sr.ReadLine()) != null) {
                    if (line.Length == 0 || line[0] == ',') continue;
                    if (!line.StartsWith("perk", StringComparison.OrdinalIgnoreCase)) continue;
                    var cols = ParseCsvLine(line);
                    if (cols.Count <= idxEn) continue;
                    string k = cols[0].Trim();
                    if (k.Length == 0) continue;
                    if (cols.Count > idxZh && !string.IsNullOrEmpty(cols[idxZh])) zhMap[k] = cols[idxZh].Trim();
                    if (!string.IsNullOrEmpty(cols[idxEn])) enMap[k] = cols[idxEn].Trim();
                }
            }
        }

        static Dictionary<string, PerkDef> ParsePerkListLua(string luaText, Dictionary<string, string> zhMap, Dictionary<string, string> enMap) {
            var defs = new Dictionary<string, PerkDef>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(luaText)) return defs;

            // Only parse the main perk_list table before any helper functions
            int startIdx = luaText.IndexOf("perk_list =", StringComparison.Ordinal);
            if (startIdx < 0) startIdx = 0;
            string bodyAll = luaText.Substring(startIdx);

            // Match each perk entry by `id = "..."` up to the next top-level `id = "..."` or end of table
            var idMatches = Regex.Matches(bodyAll, @"(?m)^[ \t]+id\s*=\s*""([A-Z0-9_]+)""\s*,");
            for (int i = 0; i < idMatches.Count; i++) {
                string id = idMatches[i].Groups[1].Value.Trim();
                if (defs.ContainsKey(id)) continue; // keep first canonical definition
                int segStart = idMatches[i].Index;
                int segEnd = (i + 1 < idMatches.Count) ? idMatches[i + 1].Index : bodyAll.Length;
                string b = bodyAll.Substring(segStart, segEnd - segStart);
                // Skip entries without ui_name (non-perk helper tables)
                var mUi = Regex.Match(b, @"ui_name\s*=\s*""([^""]+)""");
                if (!mUi.Success) continue;

                string uiKey = mUi.Groups[1].Value.Trim();
                string cleanKey = uiKey.StartsWith("$") ? uiKey.Substring(1) : uiKey;

                var mStack = Regex.Match(b, @"stackable\s*=\s*([A-Z_]+)");
                string stackRaw = mStack.Success ? mStack.Groups[1].Value : "STACKABLE_NO";
                bool isStackable = (stackRaw == "STACKABLE_YES" || stackRaw == "STACKABLE_MAX_AMOUNT");

                var mMax = Regex.Match(b, @"stackable_maximum\s*=\s*(\d+)");
                int? stackMax = mMax.Success ? (int?)int.Parse(mMax.Groups[1].Value) : null;

                var mPool = Regex.Match(b, @"max_in_perk_pool\s*=\s*(\d+)");
                int? maxPool = mPool.Success ? (int?)int.Parse(mPool.Groups[1].Value) : null;

                var mGe = Regex.Match(b, @"game_effect\s*=\s*""([^""]+)""");
                var mGe2 = Regex.Match(b, @"game_effect2\s*=\s*""([^""]+)""");

                string zh = zhMap.ContainsKey(cleanKey) ? zhMap[cleanKey] : "";
                string en = enMap.ContainsKey(cleanKey) ? enMap[cleanKey] : id;

                defs[id] = new PerkDef {
                    Id = id,
                    UiNameKey = uiKey,
                    NameZh = string.IsNullOrEmpty(zh) ? en : zh,
                    NameEn = en,
                    StackableRaw = stackRaw,
                    IsStackable = isStackable,
                    StackableMax = stackMax,
                    MaxInPool = maxPool,
                    StackableIsRare = Regex.IsMatch(b, @"stackable_is_rare\s*=\s*true"),
                    OneOffEffect = Regex.IsMatch(b, @"one_off_effect\s*=\s*true"),
                    GameEffect = mGe.Success ? mGe.Groups[1].Value : "",
                    GameEffect2 = mGe2.Success ? mGe2.Groups[1].Value : ""
                };
            }
            return defs;
        }

        static Dictionary<string, PerkRule> GetMechanismRules() {
            return new Dictionary<string, PerkRule>(StringComparer.OrdinalIgnoreCase) {
                // 机制上限 & 长线风险规则（基于 Noita 原版 Lua 与引擎机制）
                { "STAINLESS_ARMOUR", new PerkRule { MechCap = 16, MechCapText = "无池上限（16层近免伤，32层浮点极限）" } },
                { "REPELLING_CAPE",   new PerkRule { MechCap = 8,  MechCapText = "原版上限 8（4层已极速去污）", RiskThreshold = 5, RiskNote = "层数过高时更难主动沾染活水/信息素/狂暴等有益液体" } },
                { "SHIELD",           new PerkRule { MechCap = 5,  MechCapText = "原版上限 5", RiskThreshold = 5, RiskNote = "层数过高护盾半径过大，易提前引爆近身爆炸物" } },
                { "EXTRA_PERK",       new PerkRule { MechCap = 5,  MechCapText = "原版上限 5" } },
                { "PERKS_LOTTERY",    new PerkRule { MechCap = 6,  MechCapText = "原版上限 6（约98.4%保留率）" } },
                { "GENOME_MORE_LOVE", new PerkRule { MechCap = 4,  MechCapText = "无池上限（4层即达敌对和平阈值）" } },
                { "EXTRA_SLOTS",      new PerkRule { MechCap = 26, MechCapText = "法杖最大容量上限 26 槽" } },
                { "CRITICAL_HIT",     new PerkRule { MechCap = 20, MechCapText = "无池上限（20层满100%基础暴击，超出触发超暴击）" } },
                { "GLASS_CANNON",     new PerkRule { MechCap = 2,  MechCapText = "伤害倍率 2 层封顶（锁死 50 HP）", RiskThreshold = 1, RiskNote = "锁死 50 生命上限且爆炸范围极大，长线成神高危" } },
                { "MOVEMENT_FASTER",  new PerkRule { MechCap = null, MechCapText = "无硬上限（建议 ≤3 层）", RiskThreshold = 3, RiskNote = "叠加过多移速失控，易高速撞入变形魔药或危险地形" } },
                { "FASTER_LEVITATION",new PerkRule { MechCap = null, MechCapText = "无硬上限（建议 ≤3 层）", RiskThreshold = 3, RiskNote = "叠加过多上升速度过快，狭窄空间极难微操" } },
                { "HOVER_BOOST",      new PerkRule { MechCap = null, MechCapText = "无硬上限（建议 ≤3 层）", RiskThreshold = 4, RiskNote = "叠加过多悬浮惯性/时长偏高，影响精准落点" } },
                { "STRONG_KICK",      new PerkRule { MechCap = null, MechCapText = "无硬上限（建议 ≤2 层）", RiskThreshold = 3, RiskNote = "叠加过多易将雕像/箱子/物理道具踢飞穿墙" } },
                { "EXTRA_KNOCKBACK",  new PerkRule { MechCap = null, MechCapText = "无硬上限（建议 ≤2 层）", RiskThreshold = 2, RiskNote = "叠加过多会将敌人/道具击飞过远或导致自身反冲失控" } },
                { "PROJECTILE_REPULSION", new PerkRule { MechCap = null, MechCapText = "无硬上限（慎叠）", RiskThreshold = 2, RiskNote = "每层增加受到的投射物伤害倍率(x1.26)，且层数高会弹飞自己的治疗弹/黑洞/传送弹" } },
                { "CONCENTRATED_SPELLS",  new PerkRule { MechCap = null, MechCapText = "无硬上限（慎叠）", RiskThreshold = 1, RiskNote = "给所有投射物(含治疗弹)附加伤害与后坐力，易导致治疗杖反伤自杀" } },
                { "BOUNCE",           new PerkRule { MechCap = null, MechCapText = "无硬上限", RiskThreshold = 1, RiskNote = "延长投射物寿命并改变轨迹，可能干扰精密黑洞/传送杖" } },
                { "PROJECTILE_HOMING",new PerkRule { MechCap = null, MechCapText = "无硬上限", RiskThreshold = 1, RiskNote = "可能拉偏传送弹/黑洞或将危险投射物引向非预期目标" } },
                { "BREATH_UNDERWATER",new PerkRule { MechCap = 1,  MechCapText = "呼吸效果 1 层即满（多叠仅改浮力）", NoGainOnRepeat = true, RiskThreshold = 2, RiskNote = "水下呼吸不叠加，重复拾取仅会大幅改变水中浮力/阻力手感" } },
                { "LASER_AIM",        new PerkRule { MechCap = 1,  MechCapText = "瞄准线 1 层即完整显示", NoGainOnRepeat = true } },
                { "ADVENTURER",       new PerkRule { MechCap = null, MechCapText = "无硬上限（切新图回血量叠加）" } },
                { "RESPAWN",          new PerkRule { MechCap = null, MechCapText = "无硬上限（一次性消耗，死一次减1层）" } },
                { "LOW_HP_DAMAGE_BOOST", new PerkRule { MechCap = null, MechCapText = "无硬上限（低血量时生效）" } },
                { "FASTER_WANDS",     new PerkRule { MechCap = null, MechCapText = "无硬上限（直接修改当前随身法杖延迟）" } },
                { "EXTRA_HP",         new PerkRule { MechCap = null, MechCapText = "无硬上限（每层当前血量上限 x1.5）" } },
                { "MEGA_BEAM_STONE",  new PerkRule { MechCap = null, MechCapText = "无硬上限（每次额外生成一颗光束石）" } }
            };
        }

        static Dictionary<string, object> AnalyzePerks(string saveDir, string noitaDirOverride) {
            string playerPath = Path.Combine(saveDir, "player.xml");
            string wsPath = Path.Combine(saveDir, "world_state.xml");
            if (!File.Exists(playerPath) || !File.Exists(wsPath))
                throw new Exception("未找到 player.xml 或 world_state.xml：" + saveDir);

            string noitaDir = FindNoitaInstallDir(noitaDirOverride);
            var zhMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var enMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var catalog = new Dictionary<string, PerkDef>(StringComparer.OrdinalIgnoreCase);
            bool loadedFromGame = false;

            if (!string.IsNullOrEmpty(noitaDir)) {
                string csvPath = Path.Combine(noitaDir, @"data\translations\common.csv");
                string wakPath = Path.Combine(noitaDir, @"data\data.wak");
                LoadTranslations(csvPath, out zhMap, out enMap);
                string luaText = ReadFileFromWak(wakPath, "data/scripts/perks/perk_list.lua");
                catalog = ParsePerkListLua(luaText, zhMap, enMap);
                loadedFromGame = catalog.Count > 0;
            }

            // Build reverse lookup: ui_name -> PerkDef
            var uiNameToDef = new Dictionary<string, PerkDef>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in catalog.Values) {
                if (!string.IsNullOrEmpty(d.UiNameKey) && !uiNameToDef.ContainsKey(d.UiNameKey))
                    uiNameToDef[d.UiNameKey] = d;
            }

            // Read XMLs using FileShare.ReadWrite so it works safely while Noita is running
            var wsDoc = LoadXmlShared(wsPath);
            var playerDoc = LoadXmlShared(playerPath);
            DateTime pTime = File.GetLastWriteTime(playerPath);
            DateTime wTime = File.GetLastWriteTime(wsPath);

            // 1. Global pickup counts from world_state.xml
            var pickupCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var globals = wsDoc.SelectNodes("//WorldStateComponent/lua_globals/E");
            if (globals != null) {
                foreach (XmlNode n in globals) {
                    string k = n.Attributes["key"] != null ? n.Attributes["key"].Value : "";
                    string v = n.Attributes["value"] != null ? n.Attributes["value"].Value : "";
                    if (k.StartsWith("PERK_PICKED_") && k.EndsWith("_PICKUP_COUNT")) {
                        string id = k.Substring("PERK_PICKED_".Length, k.Length - "PERK_PICKED_".Length - "_PICKUP_COUNT".Length);
                        int cnt;
                        if (int.TryParse(v, out cnt) && cnt > 0) pickupCounts[id] = cnt;
                    }
                }
            }

            // 2. Active perk entities from player.xml
            var uiIconCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var iconNodes = playerDoc.SelectNodes("/Entity/Entity/UIIconComponent");
            if (iconNodes != null) {
                foreach (XmlNode n in iconNodes) {
                    string uname = n.Attributes["name"] != null ? n.Attributes["name"].Value : "";
                    if (string.IsNullOrEmpty(uname)) continue;
                    if (!uiIconCounts.ContainsKey(uname)) uiIconCounts[uname] = 0;
                    uiIconCounts[uname]++;
                }
            }

            var gameEffectCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            int respawnActive = 0;
            int respawnSpent = 0;
            var geNodes = playerDoc.SelectNodes("/Entity/Entity/GameEffectComponent");
            if (geNodes != null) {
                foreach (XmlNode n in geNodes) {
                    string eff = n.Attributes["effect"] != null ? n.Attributes["effect"].Value : "";
                    if (string.IsNullOrEmpty(eff)) continue;
                    if (eff == "RESPAWN") {
                        string mc = n.Attributes["mCounter"] != null ? n.Attributes["mCounter"].Value : "0";
                        if (mc == "0") respawnActive++; else respawnSpent++;
                    }
                    if (!gameEffectCounts.ContainsKey(eff)) gameEffectCounts[eff] = 0;
                    gameEffectCounts[eff]++;
                }
            }

            int shieldEntities = 0;
            var shNodes = playerDoc.SelectNodes("/Entity/Entity[EnergyShieldComponent]");
            if (shNodes != null) {
                foreach (XmlNode n in shNodes) {
                    string tags = n.Attributes["tags"] != null ? n.Attributes["tags"].Value : "";
                    if (tags.IndexOf("perk_entity", StringComparison.OrdinalIgnoreCase) >= 0) shieldEntities++;
                }
            }

            // Union all owned perk IDs (from world_state + player UI icons)
            var ownedIds = new HashSet<string>(pickupCounts.Keys, StringComparer.OrdinalIgnoreCase);
            foreach (var uiKey in uiIconCounts.Keys) {
                PerkDef d;
                if (uiNameToDef.TryGetValue(uiKey, out d)) {
                    ownedIds.Add(d.Id);
                }
            }

            var rules = GetMechanismRules();
            var perkItems = new List<Dictionary<string, object>>();
            int totalPickups = 0;
            int totalActive = 0;
            int atCapCount = 0;
            int noGainCount = 0;
            int riskCount = 0;

            foreach (var id in ownedIds.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)) {
                PerkDef def = catalog.ContainsKey(id) ? catalog[id] : null;
                PerkRule rule = rules.ContainsKey(id) ? rules[id] : null;

                int picked = pickupCounts.ContainsKey(id) ? pickupCounts[id] : 0;
                int iconCount = (def != null && !string.IsNullOrEmpty(def.UiNameKey) && uiIconCounts.ContainsKey(def.UiNameKey))
                    ? uiIconCounts[def.UiNameKey] : 0;

                // Determine actual active stacks
                int active = iconCount;
                string activeNote = "";
                if (id.Equals("RESPAWN", StringComparison.OrdinalIgnoreCase)) {
                    active = respawnActive;
                    if (respawnSpent > 0) activeNote = string.Format("已消耗 {0} 层", respawnSpent);
                } else if (id.Equals("SHIELD", StringComparison.OrdinalIgnoreCase)) {
                    active = shieldEntities > 0 ? shieldEntities : iconCount;
                } else if (active == 0 && picked > 0 && def != null && def.OneOffEffect) {
                    active = picked;
                    activeNote = "一次性永久生效";
                } else if (active != picked) {
                    if (def != null && !def.IsStackable && active == 1 && picked > 1)
                        activeNote = "重复拾取未叠加";
                    else
                        activeNote = active < picked ? "部分已移除/消耗" : "含其他来源加成";
                }

                // Determine stackability & cap
                bool stackable = def != null ? def.IsStackable : true;
                int? capNum = null;
                string capDisplay = "无硬上限";
                if (!stackable) {
                    capNum = 1;
                    capDisplay = "1（不可叠加）";
                } else if (rule != null && !string.IsNullOrEmpty(rule.MechCapText)) {
                    capNum = rule.MechCap ?? (def != null ? def.StackableMax : null);
                    capDisplay = rule.MechCapText;
                } else if (def != null && def.StackableMax.HasValue) {
                    capNum = def.StackableMax.Value;
                    capDisplay = "原版上限 " + capNum.Value;
                }

                bool isNoGainOnRepeat = (!stackable) || (rule != null && rule.NoGainOnRepeat);
                bool isAtCap = capNum.HasValue && (active >= capNum.Value || picked >= capNum.Value);
                bool hasRisk = (rule != null && !string.IsNullOrEmpty(rule.RiskNote));
                bool riskTriggered = hasRisk && rule.RiskThreshold.HasValue && active >= rule.RiskThreshold.Value;

                if (isAtCap) atCapCount++;
                if (isNoGainOnRepeat) noGainCount++;
                if (hasRisk) riskCount++;
                totalPickups += picked;
                totalActive += active;

                perkItems.Add(new Dictionary<string, object> {
                    { "id", id },
                    { "nameZh", def != null ? def.NameZh : id },
                    { "nameEn", def != null ? def.NameEn : id },
                    { "uiNameKey", def != null ? def.UiNameKey : "" },
                    { "pickupCount", picked },
                    { "activeStacks", active },
                    { "activeNote", activeNote },
                    { "stackable", stackable },
                    { "luaStackMax", def != null && def.StackableMax.HasValue ? (object)def.StackableMax.Value : null },
                    { "mechCap", capNum.HasValue ? (object)capNum.Value : null },
                    { "capDisplay", capDisplay },
                    { "isAtCap", isAtCap },
                    { "isNoGainOnRepeat", isNoGainOnRepeat },
                    { "repeatWastedCount", (isNoGainOnRepeat && picked > 1) ? (picked - 1) : 0 },
                    { "hasOverstackRisk", hasRisk },
                    { "riskTriggered", riskTriggered },
                    { "riskThreshold", (rule != null && rule.RiskThreshold.HasValue) ? (object)rule.RiskThreshold.Value : null },
                    { "riskNote", (rule != null && !string.IsNullOrEmpty(rule.RiskNote)) ? rule.RiskNote : "" }
                });
            }

            return new Dictionary<string, object> {
                { "saveDir", saveDir },
                { "noitaDir", noitaDir },
                { "loadedFromGameFiles", loadedFromGame },
                { "catalogCount", catalog.Count },
                { "playerSavedAt", pTime.ToString("yyyy-MM-dd HH:mm:ss") },
                { "worldStateSavedAt", wTime.ToString("yyyy-MM-dd HH:mm:ss") },
                { "uniquePerkCount", perkItems.Count },
                { "totalPickups", totalPickups },
                { "totalActiveStacks", totalActive },
                { "atCapCount", atCapCount },
                { "noGainOnRepeatCount", noGainCount },
                { "overstackRiskCount", riskCount },
                { "perks", perkItems }
            };
        }

        static void RemoveXmlNodeTidy(XmlNode n) {
            if (n == null || n.ParentNode == null) return;
            if (n.NextSibling != null && n.NextSibling.NodeType == XmlNodeType.Whitespace) {
                n.ParentNode.RemoveChild(n.NextSibling);
            }
            n.ParentNode.RemoveChild(n);
        }

        static void SaveXmlAtomic(XmlDocument doc, string path) {
            string tmp = path + ".tmp";
            using (var xw = new XmlTextWriter(tmp, new UTF8Encoding(false))) {
                doc.Save(xw);
            }
            File.Delete(path);
            File.Move(tmp, path);
        }

        static Dictionary<string, object> ReducePerk(string saveDir, string perkIdRaw, int targetStacks, string noitaDirOverride, bool dryRun) {
            if (string.IsNullOrWhiteSpace(perkIdRaw)) throw new Exception("请指定天赋 ID（例如 FASTER_LEVITATION）。");
            if (targetStacks < 0) throw new Exception("目标层数不能小于 0。");

            string perkId = perkIdRaw.Trim().ToUpperInvariant();
            string playerPath = Path.Combine(saveDir, "player.xml");
            string wsPath = Path.Combine(saveDir, "world_state.xml");
            string worldDir = Path.Combine(saveDir, "world");
            if (!File.Exists(playerPath) || !File.Exists(wsPath))
                throw new Exception("未找到 player.xml 或 world_state.xml：" + saveDir);

            // Load vanilla perk catalog & translations
            string noitaDir = FindNoitaInstallDir(noitaDirOverride);
            if (string.IsNullOrEmpty(noitaDir))
                throw new Exception("未定位到 Noita 安装目录，无法核对原版 perk_list.lua。");

            Dictionary<string, string> zhMap, enMap;
            LoadTranslations(Path.Combine(noitaDir, @"data\translations\common.csv"), out zhMap, out enMap);
            string luaText = ReadFileFromWak(Path.Combine(noitaDir, @"data\data.wak"), "data/scripts/perks/perk_list.lua");
            var catalog = ParsePerkListLua(luaText, zhMap, enMap);

            if (!catalog.ContainsKey(perkId))
                throw new Exception("原版 perk_list.lua 中不存在天赋 ID：" + perkId);
            PerkDef def = catalog[perkId];

            // Load XMLs preserving formatting
            var playerDoc = new XmlDocument();
            playerDoc.PreserveWhitespace = true;
            playerDoc.Load(playerPath);

            var wsDoc = new XmlDocument();
            wsDoc.PreserveWhitespace = true;
            wsDoc.Load(wsPath);

            // Read current global pickup counts
            var allPickups = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            XmlNode targetPickupNode = null;
            string pickupKey = "PERK_PICKED_" + perkId + "_PICKUP_COUNT";
            var globalNodes = wsDoc.SelectNodes("//WorldStateComponent/lua_globals/E");
            if (globalNodes != null) {
                foreach (XmlNode n in globalNodes) {
                    string k = n.Attributes["key"] != null ? n.Attributes["key"].Value : "";
                    string v = n.Attributes["value"] != null ? n.Attributes["value"].Value : "";
                    if (k.Equals(pickupKey, StringComparison.OrdinalIgnoreCase)) targetPickupNode = n;
                    if (k.StartsWith("PERK_PICKED_") && k.EndsWith("_PICKUP_COUNT")) {
                        string id = k.Substring("PERK_PICKED_".Length, k.Length - "PERK_PICKED_".Length - "_PICKUP_COUNT".Length);
                        int c;
                        if (int.TryParse(v, out c)) allPickups[id] = c;
                    }
                }
            }

            int currentPickup = allPickups.ContainsKey(perkId) ? allPickups[perkId] : 0;

            // Find matching UIIcon entities on player
            var uiEntities = new List<XmlNode>();
            if (!string.IsNullOrEmpty(def.UiNameKey)) {
                foreach (XmlNode child in playerDoc.SelectNodes("/Entity/Entity")) {
                    var ui = child.SelectSingleNode("UIIconComponent");
                    if (ui != null && ui.Attributes["name"] != null && ui.Attributes["name"].Value == def.UiNameKey) {
                        uiEntities.Add(child);
                    }
                }
            }

            // Find matching GameEffect entities on player (if perk has game_effect)
            var geEntities = new List<XmlNode>();
            if (!string.IsNullOrEmpty(def.GameEffect)) {
                foreach (XmlNode child in playerDoc.SelectNodes("/Entity/Entity")) {
                    var ge = child.SelectSingleNode("GameEffectComponent");
                    if (ge != null && ge.Attributes["effect"] != null && ge.Attributes["effect"].Value == def.GameEffect) {
                        if (perkId == "RESPAWN") {
                            string mc = ge.Attributes["mCounter"] != null ? ge.Attributes["mCounter"].Value : "0";
                            if (mc != "0") continue; // only active unspent respawn
                        }
                        geEntities.Add(child);
                    }
                }
            }

            // Shield entities if SHIELD
            var shieldEntities = new List<XmlNode>();
            if (perkId == "SHIELD") {
                foreach (XmlNode child in playerDoc.SelectNodes("/Entity/Entity[EnergyShieldComponent]")) {
                    string tags = child.Attributes["tags"] != null ? child.Attributes["tags"].Value : "";
                    if (tags.IndexOf("perk_entity", StringComparison.OrdinalIgnoreCase) >= 0) shieldEntities.Add(child);
                }
            }

            // ShotEffectComponent for EXTRA_KNOCKBACK
            var shotEffectComps = new List<XmlNode>();
            if (perkId == "EXTRA_KNOCKBACK") {
                foreach (XmlNode comp in playerDoc.SelectNodes("/Entity/ShotEffectComponent[@extra_modifier='extra_knockback']")) {
                    shotEffectComps.Add(comp);
                }
            }

            int currentActive = (perkId == "SHIELD") ? shieldEntities.Count
                : (perkId == "RESPAWN") ? geEntities.Count
                : (uiEntities.Count > 0 ? uiEntities.Count : currentPickup);

            if (currentActive <= targetStacks && currentPickup <= targetStacks) {
                throw new Exception(string.Format("天赋 {0} ({1}) 当前仅 {2} 层（拾取 {3} 次），无需减少至 {4} 层。",
                    def.NameZh, perkId, currentActive, currentPickup, targetStacks));
            }

            // Verify this perk is safely supported for exact stack reduction
            var gravityPerks = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
                "FASTER_LEVITATION", "LOW_GRAVITY", "HIGH_GRAVITY"
            };
            var pureGlobalPerks = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
                "EXTRA_PERK", "PERKS_LOTTERY", "GENOME_MORE_LOVE"
            };
            bool isSupported = !string.IsNullOrEmpty(def.GameEffect)
                || gravityPerks.Contains(perkId)
                || pureGlobalPerks.Contains(perkId)
                || perkId == "SHIELD"
                || perkId == "EXTRA_KNOCKBACK";

            // Disallow perks that share PROTECTION_RADIOACTIVITY with BLEED_GAS when both exist unless handled explicitly
            if (def.OneOffEffect && perkId != "RESPAWN") {
                throw new Exception("不支持对一次性修改法杖/血量上限的天赋自动减层：" + perkId);
            }
            if (!isSupported) {
                throw new Exception("当前版本暂不支持自动逆算该天赋的脚本副作用：" + perkId + "（为保证存档安全已拒绝仅删图标）。");
            }

            int removeUiCount = Math.Max(0, uiEntities.Count - targetStacks);
            int removeGeCount = (!string.IsNullOrEmpty(def.GameEffect)) ? Math.Max(0, geEntities.Count - targetStacks) : 0;
            int removeShieldCount = (perkId == "SHIELD") ? Math.Max(0, shieldEntities.Count - targetStacks) : 0;
            int removeShotCount = (perkId == "EXTRA_KNOCKBACK") ? Math.Max(0, shotEffectComps.Count - targetStacks) : 0;
            int deltaStacks = Math.Max(0, currentActive - targetStacks);

            // Compute exact attribute changes
            var attrChanges = new List<Dictionary<string, object>>();
            double? oldGravity = null;
            double? newGravity = null;
            XmlNode cpcNode = playerDoc.SelectSingleNode("/Entity/CharacterPlatformingComponent");
            if (gravityPerks.Contains(perkId) && cpcNode != null && cpcNode.Attributes["pixel_gravity"] != null) {
                double gCur;
                double.TryParse(cpcNode.Attributes["pixel_gravity"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out gCur);
                oldGravity = gCur;

                // Recompute pixel_gravity from vanilla base 350.0 using ALL active gravity perks after reduction
                bool hasBleedGas = (allPickups.ContainsKey("BLEED_GAS") && allPickups["BLEED_GAS"] > 0);
                int nLow  = (perkId == "LOW_GRAVITY") ? targetStacks : (allPickups.ContainsKey("LOW_GRAVITY") ? allPickups["LOW_GRAVITY"] : 0);
                int nHigh = (perkId == "HIGH_GRAVITY") ? targetStacks : (allPickups.ContainsKey("HIGH_GRAVITY") ? allPickups["HIGH_GRAVITY"] : 0);
                int nFast = (perkId == "FASTER_LEVITATION") ? targetStacks : (allPickups.ContainsKey("FASTER_LEVITATION") ? allPickups["FASTER_LEVITATION"] : 0);

                double gCalc = 350.0;
                if (hasBleedGas) gCalc *= 0.75;
                for (int i = 0; i < nLow; i++) gCalc *= 0.6;
                for (int i = 0; i < nHigh; i++) gCalc *= 1.4;
                for (int i = 0; i < nFast; i++) gCalc = Math.Min(gCalc * 1.4, 588.0);
                newGravity = Math.Round(gCalc, 4);

                attrChanges.Add(new Dictionary<string, object> {
                    { "component", "CharacterPlatformingComponent" },
                    { "attribute", "pixel_gravity" },
                    { "before", oldGravity.Value },
                    { "after", newGravity.Value },
                    { "formula", string.Format("350{0}{1}{2}{3} = {4}",
                        hasBleedGas ? " * 0.75(瓦斯之血)" : "",
                        nLow > 0 ? (" * 0.6^" + nLow + "(低重力)") : "",
                        nHigh > 0 ? (" * 1.4^" + nHigh + "(高重力)") : "",
                        nFast > 0 ? (" * 1.4^" + nFast + "(更快漂浮,上限588)") : "",
                        newGravity.Value) }
                });
            }

            // WorldStateComponent attribute changes (e.g. GENOME_MORE_LOVE -> global_genome_relations_modifier)
            XmlNode wscNode = wsDoc.SelectSingleNode("//WorldStateComponent");
            int? oldGenomeMod = null, newGenomeMod = null;
            if (perkId == "GENOME_MORE_LOVE" && wscNode != null && wscNode.Attributes["global_genome_relations_modifier"] != null) {
                int gm;
                int.TryParse(wscNode.Attributes["global_genome_relations_modifier"].Value, out gm);
                oldGenomeMod = gm;
                newGenomeMod = gm - 25 * deltaStacks;
                attrChanges.Add(new Dictionary<string, object> {
                    { "component", "WorldStateComponent" },
                    { "attribute", "global_genome_relations_modifier" },
                    { "before", oldGenomeMod.Value },
                    { "after", newGenomeMod.Value },
                    { "formula", string.Format("{0} - 25 * {1} = {2}", oldGenomeMod.Value, deltaStacks, newGenomeMod.Value) }
                });
            }

            // Global flag handling: PERK_PICKED_<ID> is ONLY removed when targetStacks == 0
            string pickedFlagName = "PERK_PICKED_" + perkId;
            XmlNode pickedFlagNode = null;
            foreach (XmlNode fn in wsDoc.SelectNodes("//WorldStateComponent/flags/string")) {
                if (fn.InnerText.Trim().Equals(pickedFlagName, StringComparison.OrdinalIgnoreCase)) {
                    pickedFlagNode = fn;
                    break;
                }
            }
            string flagAction = (targetStacks == 0 && pickedFlagNode != null)
                ? ("移除标志 " + pickedFlagName)
                : ("保留标志 " + pickedFlagName + "（剩余 " + targetStacks + " 层）");

            // Check stale autosave files
            var autosaveToClear = new[] { ".autosave_player", ".autosave_world_state" }
                .Select(fn => Path.Combine(worldDir, fn))
                .Where(File.Exists)
                .ToList();

            if (!dryRun) {
                // 1. Remove UI icon entities (from end)
                for (int i = 0; i < removeUiCount; i++) {
                    RemoveXmlNodeTidy(uiEntities[uiEntities.Count - 1 - i]);
                }
                // 2. Remove GameEffect entities (from end)
                for (int i = 0; i < removeGeCount; i++) {
                    RemoveXmlNodeTidy(geEntities[geEntities.Count - 1 - i]);
                }
                // 3. Remove Shield entities (from end = largest radius) + update PERK_SHIELD_COUNT
                for (int i = 0; i < removeShieldCount; i++) {
                    RemoveXmlNodeTidy(shieldEntities[shieldEntities.Count - 1 - i]);
                }
                if (perkId == "SHIELD") {
                    foreach (XmlNode n in globalNodes) {
                        if (n.Attributes["key"] != null && n.Attributes["key"].Value == "PERK_SHIELD_COUNT") {
                            n.Attributes["value"].Value = targetStacks.ToString(CultureInfo.InvariantCulture);
                        }
                    }
                }
                // 4. Remove ShotEffectComponents
                for (int i = 0; i < removeShotCount; i++) {
                    RemoveXmlNodeTidy(shotEffectComps[shotEffectComps.Count - 1 - i]);
                }
                // 5. Update pixel_gravity
                if (newGravity.HasValue && cpcNode != null && cpcNode.Attributes["pixel_gravity"] != null) {
                    cpcNode.Attributes["pixel_gravity"].Value = newGravity.Value.ToString("0.####", CultureInfo.InvariantCulture);
                }
                // 6. Update global_genome_relations_modifier
                if (newGenomeMod.HasValue && wscNode != null && wscNode.Attributes["global_genome_relations_modifier"] != null) {
                    wscNode.Attributes["global_genome_relations_modifier"].Value = newGenomeMod.Value.ToString(CultureInfo.InvariantCulture);
                }
                // 7. Update PERK_PICKED_<ID>_PICKUP_COUNT
                if (targetPickupNode != null) {
                    if (targetStacks == 0) RemoveXmlNodeTidy(targetPickupNode);
                    else targetPickupNode.Attributes["value"].Value = targetStacks.ToString(CultureInfo.InvariantCulture);
                }
                // 8. Remove flag only if reduced to 0
                if (targetStacks == 0 && pickedFlagNode != null) {
                    RemoveXmlNodeTidy(pickedFlagNode);
                }

                SaveXmlAtomic(playerDoc, playerPath);
                SaveXmlAtomic(wsDoc, wsPath);

                foreach (var af in autosaveToClear) {
                    File.Delete(af);
                }
            }

            return new Dictionary<string, object> {
                { "dryRun", dryRun },
                { "perkId", perkId },
                { "nameZh", def.NameZh },
                { "nameEn", def.NameEn },
                { "beforePickupCount", currentPickup },
                { "afterPickupCount", targetStacks },
                { "beforeActiveStacks", currentActive },
                { "afterActiveStacks", targetStacks },
                { "uiEntitiesBefore", uiEntities.Count },
                { "uiEntitiesRemoved", removeUiCount },
                { "gameEffectName", def.GameEffect },
                { "gameEffectEntitiesBefore", geEntities.Count },
                { "gameEffectEntitiesRemoved", removeGeCount },
                { "shieldEntitiesRemoved", removeShieldCount },
                { "shotEffectCompsRemoved", removeShotCount },
                { "attributeChanges", attrChanges },
                { "flagAction", flagAction },
                { "autosavesCleared", autosaveToClear.Select(Path.GetFileName).ToList() }
            };
        }

        // =====================================================================
        // Wand Inspection & Vanilla-Bounded Upgrade
        // =====================================================================
        static double ParseAttrDouble(XmlNode node, string attrName, double defVal) {
            if (node == null || node.Attributes == null || node.Attributes[attrName] == null) return defVal;
            double v;
            return double.TryParse(node.Attributes[attrName].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : defVal;
        }

        static int ParseAttrInt(XmlNode node, string attrName, int defVal) {
            return (int)Math.Round(ParseAttrDouble(node, attrName, defVal));
        }

        static string GetAttrStr(XmlNode node, string attrName, string defVal) {
            if (node == null || node.Attributes == null || node.Attributes[attrName] == null) return defVal;
            return node.Attributes[attrName].Value;
        }

        static Dictionary<string, object> ExtractWandSnapshot(XmlNode wandEntity, int index) {
            var ab = wandEntity.SelectSingleNode("AbilityComponent[@use_gun_script='1']");
            var gc = ab != null ? ab.SelectSingleNode("gun_config") : null;
            var gac = ab != null ? ab.SelectSingleNode("gunaction_config") : null;

            double mana = ParseAttrDouble(ab, "mana", 0);
            double manaMax = ParseAttrDouble(ab, "mana_max", 0);
            double manaCharge = ParseAttrDouble(ab, "mana_charge_speed", 0);
            int cap = ParseAttrInt(gc, "deck_capacity", 0);
            int shuffle = ParseAttrInt(gc, "shuffle_deck_when_empty", 0);
            int actionsPerRound = ParseAttrInt(gc, "actions_per_round", 1);
            double reloadFrames = ParseAttrDouble(gc, "reload_time", 0);
            double castFrames = ParseAttrDouble(gac, "fire_rate_wait", 0);
            double spread = ParseAttrDouble(gac, "spread_degrees", 0);
            double speedMult = ParseAttrDouble(gac, "speed_multiplier", 1);
            string uiName = GetAttrStr(ab, "ui_name", "Wand");
            string sprite = GetAttrStr(ab, "sprite_file", "");

            int alwaysCasts = 0;
            var spells = new List<string>();
            foreach (XmlNode child in wandEntity.SelectNodes("Entity")) {
                var act = child.SelectSingleNode("ItemActionComponent");
                if (act == null) continue;
                var ic = child.SelectSingleNode("ItemComponent");
                bool perm = (ic != null && GetAttrStr(ic, "permanently_attached", "0") == "1");
                if (perm) alwaysCasts++;
                spells.Add(GetAttrStr(act, "action_id", ""));
            }

            return new Dictionary<string, object> {
                { "index", index },
                { "uiName", uiName },
                { "displayName", uiName == "$item_kantele" ? "康特勒琴 ($item_kantele)" : uiName },
                { "spriteFile", sprite },
                { "mana", Math.Round(mana, 2) },
                { "manaMax", Math.Round(manaMax, 2) },
                { "manaChargeSpeed", Math.Round(manaCharge, 2) },
                { "deckCapacity", cap },
                { "alwaysCastCount", alwaysCasts },
                { "shuffle", shuffle != 0 },
                { "actionsPerRound", actionsPerRound },
                { "castDelayFrames", Math.Round(castFrames, 2) },
                { "castDelaySec", Math.Round(castFrames / 60.0, 3) },
                { "reloadTimeFrames", Math.Round(reloadFrames, 2) },
                { "reloadTimeSec", Math.Round(reloadFrames / 60.0, 3) },
                { "spreadDegrees", Math.Round(spread, 2) },
                { "speedMultiplier", Math.Round(speedMult, 4) },
                { "spellCount", spells.Count },
                { "spells", spells }
            };
        }

        static Dictionary<string, object> ListWands(string saveDir) {
            string playerPath = Path.Combine(saveDir, "player.xml");
            if (!File.Exists(playerPath)) throw new Exception("未找到 player.xml：" + playerPath);
            var pDoc = LoadXmlShared(playerPath);
            var nodes = pDoc.SelectNodes("/Entity/Entity[@name='inventory_quick']/Entity[AbilityComponent[@use_gun_script='1']]");
            var list = new List<object>();
            int idx = 0;
            if (nodes != null) {
                foreach (XmlNode w in nodes) {
                    idx++;
                    list.Add(ExtractWandSnapshot(w, idx));
                }
            }
            return new Dictionary<string, object> {
                { "saveDir", saveDir },
                { "wandCount", list.Count },
                { "wands", list }
            };
        }

        static Dictionary<string, object> UpgradeWand(
            string saveDir,
            string wandSelector,
            double? targetManaMax,
            double? targetManaCharge,
            int? targetCap,
            double? targetCastDelaySec,
            double? targetReloadTimeSec,
            bool enforceVanillaBounds,
            bool dryRun)
        {
            string playerPath = Path.Combine(saveDir, "player.xml");
            string worldDir = Path.Combine(saveDir, "world");
            if (!File.Exists(playerPath)) throw new Exception("未找到 player.xml：" + playerPath);

            var pDoc = new XmlDocument();
            pDoc.PreserveWhitespace = true;
            if (dryRun) {
                using (var fs = new FileStream(playerPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var sr = new StreamReader(fs, Encoding.UTF8)) {
                    pDoc.Load(sr);
                }
            } else {
                pDoc.Load(playerPath);
            }

            var wandNodes = pDoc.SelectNodes("/Entity/Entity[@name='inventory_quick']/Entity[AbilityComponent[@use_gun_script='1']]");
            if (wandNodes == null || wandNodes.Count == 0) throw new Exception("玩家快捷栏中未找到任何法杖。");

            XmlNode selectedWand = null;
            int selectedIndex = 0;
            int parsedIdx;
            bool isNum = int.TryParse(wandSelector.Trim(), out parsedIdx);

            for (int i = 0; i < wandNodes.Count; i++) {
                var w = wandNodes[i];
                var ab = w.SelectSingleNode("AbilityComponent[@use_gun_script='1']");
                string uiName = GetAttrStr(ab, "ui_name", "");
                if (isNum) {
                    if (i + 1 == parsedIdx) { selectedWand = w; selectedIndex = i + 1; break; }
                } else {
                    if (uiName.IndexOf(wandSelector.Trim(), StringComparison.OrdinalIgnoreCase) >= 0) {
                        selectedWand = w; selectedIndex = i + 1; break;
                    }
                }
            }
            if (selectedWand == null)
                throw new Exception("未找到匹配的随身法杖：" + wandSelector);

            var beforeSnap = ExtractWandSnapshot(selectedWand, selectedIndex);
            var abNode = selectedWand.SelectSingleNode("AbilityComponent[@use_gun_script='1']");
            var gcNode = abNode.SelectSingleNode("gun_config");
            var gacNode = abNode.SelectSingleNode("gunaction_config");

            double curManaMax = (double)beforeSnap["manaMax"];
            double curManaCharge = (double)beforeSnap["manaChargeSpeed"];
            int curCap = (int)beforeSnap["deckCapacity"];
            int alwaysCasts = (int)beforeSnap["alwaysCastCount"];
            int curSpellCount = (int)beforeSnap["spellCount"];
            double curCastFrames = (double)beforeSnap["castDelayFrames"];
            double curReloadFrames = (double)beforeSnap["reloadTimeFrames"];

            double newManaMax = targetManaMax.HasValue ? targetManaMax.Value : curManaMax;
            double newManaCharge = targetManaCharge.HasValue ? targetManaCharge.Value : curManaCharge;
            int newCap = targetCap.HasValue ? targetCap.Value : curCap;
            double newCastFrames = targetCastDelaySec.HasValue ? Math.Round(targetCastDelaySec.Value * 60.0, 2) : curCastFrames;
            double newReloadFrames = targetReloadTimeSec.HasValue ? Math.Round(targetReloadTimeSec.Value * 60.0, 2) : curReloadFrames;

            // Vanilla perk simulation & reachability proof
            var simNotes = new List<string>();
            if (enforceVanillaBounds) {
                if (newManaMax > 20000.0) throw new Exception("超出原版 EXTRA_MANA 最大法力上限 20000。");
                if (newManaCharge > 20000.0) throw new Exception("超出原版 EXTRA_MANA 法力恢复上限 20000/s。");
                int maxVanillaCap = 25 + alwaysCasts;
                if (newCap > maxVanillaCap) throw new Exception("超出原版 EXTRA_SLOTS 容量上限 " + maxVanillaCap + " 格。");
                if (newCap < curSpellCount) throw new Exception("目标容量不能小于当前已装备法术数量 (" + curSpellCount + ")。");
                if (newCastFrames <= -25.0) throw new Exception("目标施法延迟超出原版 FASTER_WANDS 渐近下限 (-25 帧 / -0.417s)。");
                if (newReloadFrames <= -25.0) throw new Exception("目标充能时间超出原版 FASTER_WANDS 渐近下限 (-25 帧 / -0.417s)。");
            }

            // Simulate FASTER_WANDS iterations: x_{n+1} = 0.8 * x_n - 5 (asymptote = -25 frames = -0.4167s)
            int fasterSteps = 0;
            double simC = curCastFrames, simR = curReloadFrames;
            while ((simC > newCastFrames || simR > newReloadFrames) && fasterSteps < 100) {
                simC = simC * 0.8 - 5.0;
                simR = simR * 0.8 - 5.0;
                fasterSteps++;
            }
            simNotes.Add(string.Format("FASTER_WANDS (x*0.8-5, 极限-25帧/-0.417s)：需约 {0} 层可使施法延迟/充能时间越过 {1}f/{2}f ({3:F2}s/{4:F2}s)",
                fasterSteps, newCastFrames, newReloadFrames, newCastFrames / 60.0, newReloadFrames / 60.0));

            // Simulate EXTRA_MANA average iterations: mana_max += avg(300) cap 20000; charge += avg(200) cap 20000
            int manaStepsMax = (int)Math.Ceiling(Math.Max(0, newManaMax - curManaMax) / 300.0);
            int manaStepsChg = (int)Math.Ceiling(Math.Max(0, newManaCharge - curManaCharge) / 200.0);
            int extraManaSteps = Math.Max(manaStepsMax, manaStepsChg);
            simNotes.Add(string.Format("EXTRA_MANA (上限 20000 / 20000)：约需 {0} 层高魔低容可刷满最大法力与法力恢复", extraManaSteps));

            // Simulate EXTRA_SLOTS iterations: cap += avg(2) cap 25+alwaysCasts
            int slotsFrom = extraManaSteps > 0 ? Math.Max(1, alwaysCasts + 1) : curCap;
            int extraSlotSteps = (int)Math.Ceiling(Math.Max(0, newCap - slotsFrom) / 2.0);
            simNotes.Add(string.Format("EXTRA_SLOTS (上限 {0} 格)：高魔低容刷满后约需 {1} 层额外魔杖容量可拉满至 {2} 格", 25 + alwaysCasts, extraSlotSteps, newCap));

            var autosaveToClear = new[] { ".autosave_player" }
                .Select(fn => Path.Combine(worldDir, fn))
                .Where(File.Exists)
                .ToList();

            if (!dryRun) {
                abNode.Attributes["mana_max"].Value = newManaMax.ToString("0.####", CultureInfo.InvariantCulture);
                abNode.Attributes["mana"].Value = newManaMax.ToString("0.####", CultureInfo.InvariantCulture);
                abNode.Attributes["mana_charge_speed"].Value = newManaCharge.ToString("0.####", CultureInfo.InvariantCulture);
                gcNode.Attributes["deck_capacity"].Value = newCap.ToString(CultureInfo.InvariantCulture);
                gacNode.Attributes["fire_rate_wait"].Value = newCastFrames.ToString("0.####", CultureInfo.InvariantCulture);
                gcNode.Attributes["reload_time"].Value = newReloadFrames.ToString("0.####", CultureInfo.InvariantCulture);

                SaveXmlAtomic(pDoc, playerPath);
                foreach (var af in autosaveToClear) File.Delete(af);
            }

            // Build after snapshot preview
            var afterSnap = new Dictionary<string, object>(beforeSnap);
            afterSnap["mana"] = Math.Round(newManaMax, 2);
            afterSnap["manaMax"] = Math.Round(newManaMax, 2);
            afterSnap["manaChargeSpeed"] = Math.Round(newManaCharge, 2);
            afterSnap["deckCapacity"] = newCap;
            afterSnap["castDelayFrames"] = Math.Round(newCastFrames, 2);
            afterSnap["castDelaySec"] = Math.Round(newCastFrames / 60.0, 3);
            afterSnap["reloadTimeFrames"] = Math.Round(newReloadFrames, 2);
            afterSnap["reloadTimeSec"] = Math.Round(newReloadFrames / 60.0, 3);

            return new Dictionary<string, object> {
                { "dryRun", dryRun },
                { "wandIndex", selectedIndex },
                { "vanillaReachable", true },
                { "simulationNotes", simNotes },
                { "before", beforeSnap },
                { "after", afterSnap },
                { "autosavesCleared", autosaveToClear.Select(Path.GetFileName).ToList() }
            };
        }

        // =====================================================================
        // Entity Binary Scanner & 2D Terrain + Entity Map Renderer (Read-Only)
        // =====================================================================
        class ParsedEntityRecord {
            public string Name;
            public string NameZh;
            public string FileName;
            public string Tags;
            public float X;
            public float Y;
            public double? HpRaw;
            public double? MaxHpRaw;
            public string SourceFile;
            public string SourceTime;
            public string Category;
            public int Pw;
            public string PwLabel;
            public double Dx;
            public double Dy;
            public double Distance;
            public string DirectionText;
        }

        static double ReadBEDouble(byte[] b, int p) {
            byte[] t = new byte[8];
            for (int i = 0; i < 8; i++) t[i] = b[p + 7 - i];
            return BitConverter.ToDouble(t, 0);
        }

        static float ReadBESingle(byte[] b, int p) {
            byte[] t = new byte[4] { b[p + 3], b[p + 2], b[p + 1], b[p] };
            return BitConverter.ToSingle(t, 0);
        }

        static uint ReadBEU32(byte[] b, int p) {
            return ((uint)b[p] << 24) | ((uint)b[p + 1] << 16) | ((uint)b[p + 2] << 8) | b[p + 3];
        }

        static bool IsPrintableAscii(byte[] b, int start, int len) {
            for (int i = 0; i < len; i++) {
                byte c = b[start + i];
                if (c < 0x20 || c > 0x7E) return false;
            }
            return true;
        }

        static void LoadAllTranslations(string csvPath, out Dictionary<string, string> zhMap, out Dictionary<string, string> enMap) {
            zhMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            enMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!File.Exists(csvPath)) return;
            using (var fs = new FileStream(csvPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var sr = new StreamReader(fs, Encoding.UTF8)) {
                string headerLine = sr.ReadLine();
                if (headerLine == null) return;
                var hdr = ParseCsvLine(headerLine);
                int idxEn = hdr.FindIndex(h => h.Trim().Equals("en", StringComparison.OrdinalIgnoreCase));
                int idxZh = hdr.FindIndex(h => h.Trim().Equals("zh-cn", StringComparison.OrdinalIgnoreCase));
                if (idxEn < 0) idxEn = 1;
                if (idxZh < 0) idxZh = 9;
                string line;
                while ((line = sr.ReadLine()) != null) {
                    if (line.Length == 0 || line[0] == ',') continue;
                    var cols = ParseCsvLine(line);
                    if (cols.Count <= idxEn) continue;
                    string k = cols[0].Trim();
                    if (k.Length == 0) continue;
                    if (cols.Count > idxZh && !string.IsNullOrEmpty(cols[idxZh])) zhMap[k] = cols[idxZh].Trim();
                    if (!string.IsNullOrEmpty(cols[idxEn])) enMap[k] = cols[idxEn].Trim();
                }
            }
        }

        static string ClassifyEntity(string fileName, string tags, string name) {
            string f = (fileName ?? "").ToLowerInvariant();
            string t = (tags ?? "").ToLowerInvariant();
            string n = (name ?? "").ToLowerInvariant();

            if (t.Contains("boss") || t.Contains("miniboss") || f.Contains("/boss_") || f.Contains("alchemist_boss")
                || f.Contains("boss_dragon") || f.Contains("boss_alchemist") || f.Contains("boss_limbs")
                || f.Contains("boss_wizard") || f.Contains("boss_meat") || f.Contains("boss_ghost")
                || f.Contains("boss_pit") || f.Contains("boss_robot") || f.Contains("boss_fish")
                || f.Contains("maggot_tiny") || f.Contains("gate_monster") || n.Contains("boss"))
                return "boss";

            if (t.Contains("wand") || f.Contains("/wand"))
                return "wand";

            if (t.Contains("item_pickup") || t.Contains("card_action") || t.Contains("orb")
                || f.Contains("/items/pickup/") || f.Contains("chest_") || f.Contains("/orbs/")
                || f.Contains("/books/") || f.Contains("sampo") || f.Contains("essence"))
                return "item";

            if (t.Contains("enemy") || f.Contains("/animals/"))
                return "enemy";

            return "other";
        }

        static List<ParsedEntityRecord> ParseEntitiesFromBinary(byte[] plain, string srcFile, string srcTime) {
            var results = new List<ParsedEntityRecord>();
            if (plain == null || plain.Length < 48) return results;

            // Entity header in entities_*.bin:
            // [NameLen:u32][Name][LifetimePhase:u8][FileLen:u32]["data/entities/..."][TagsLen:u32][Tags][X:f32][Y:f32][SX:f32][SY:f32][Rot:f32][CompCount:u32]
            byte[] prefix = Encoding.ASCII.GetBytes("data/entities/");
            byte[] dmgTag = Encoding.ASCII.GetBytes("DamageModelComponent");

            // Locate every valid entity header anchored by length-prefixed "data/entities/..."
            var entStarts = new List<int>();
            var entRecords = new List<ParsedEntityRecord>();

            for (int pos = 8; pos <= plain.Length - prefix.Length - 28; pos++) {
                // Quick match "data/entities/"
                bool match = true;
                for (int j = 0; j < prefix.Length; j++) {
                    if (plain[pos + j] != prefix[j]) { match = false; break; }
                }
                if (!match) continue;

                // Validate FileName length prefix at pos - 4
                int fileLen = unchecked((int)ReadBEU32(plain, pos - 4));
                if (fileLen < prefix.Length || fileLen > 240 || pos + fileLen + 28 > plain.Length) continue;
                if (!IsPrintableAscii(plain, pos, fileLen)) continue;

                // Validate LifetimePhase byte at pos - 5 (0..5)
                byte life = plain[pos - 5];
                if (life > 5) continue;

                // Read Tags immediately after FileName
                int p = pos + fileLen;
                int tagsLen = unchecked((int)ReadBEU32(plain, p));
                if (tagsLen < 0 || tagsLen > 600 || p + 4 + tagsLen + 24 > plain.Length) continue;
                p += 4;
                if (tagsLen > 0 && !IsPrintableAscii(plain, p, tagsLen)) continue;
                string tags = tagsLen > 0 ? Encoding.ASCII.GetString(plain, p, tagsLen) : "";
                p += tagsLen;

                // Read Transform: X, Y, ScaleX, ScaleY, Rot, CompCount
                float x = ReadBESingle(plain, p);
                float y = ReadBESingle(plain, p + 4);
                float sx = ReadBESingle(plain, p + 8);
                float sy = ReadBESingle(plain, p + 12);
                int compCount = unchecked((int)ReadBEU32(plain, p + 20));

                if (float.IsNaN(x) || float.IsInfinity(x) || float.IsNaN(y) || float.IsInfinity(y)) continue;
                if (Math.Abs(x) > 5000000 || Math.Abs(y) > 5000000) continue;
                if (Math.Abs(sx) > 1000 || Math.Abs(sy) > 1000 || compCount < 0 || compCount > 400) continue;

                // Recover Name before LifetimePhase (pos - 5) by scanning backwards for valid [nameLen:u32][Name]
                string entName = "";
                int nameEnd = pos - 5;
                for (int nl = 0; nl <= 96 && nameEnd - nl - 4 >= 0; nl++) {
                    uint candLen = ReadBEU32(plain, nameEnd - nl - 4);
                    if (candLen == (uint)nl && (nl == 0 || IsPrintableAscii(plain, nameEnd - nl, nl))) {
                        entName = nl > 0 ? Encoding.ASCII.GetString(plain, nameEnd - nl, nl) : "";
                        break;
                    }
                }

                string fileName = Encoding.ASCII.GetString(plain, pos, fileLen);
                entStarts.Add(p + 24);
                entRecords.Add(new ParsedEntityRecord {
                    Name = entName,
                    FileName = fileName,
                    Tags = tags,
                    X = x,
                    Y = y,
                    SourceFile = srcFile,
                    SourceTime = srcTime,
                    Category = ClassifyEntity(fileName, tags, entName)
                });
                pos = p + 23;
            }

            // Extract DamageModelComponent (hp, max_hp) within each entity's byte slice
            for (int idx = 0; idx < entRecords.Count; idx++) {
                int s = entStarts[idx];
                int e = (idx + 1 < entStarts.Count) ? Math.Max(s, entStarts[idx + 1] - 40) : plain.Length;
                for (int p = s; p <= e - dmgTag.Length - 24; p++) {
                    if (plain[p] != dmgTag[0]) continue;
                    bool m = true;
                    for (int j = 1; j < dmgTag.Length; j++) { if (plain[p + j] != dmgTag[j]) { m = false; break; } }
                    if (!m) continue;
                    if (p >= 4 && ReadBEU32(plain, p - 4) == (uint)dmgTag.Length) {
                        int cp = p + dmgTag.Length;
                        // Component header: enabled (1 byte) + tags (BE string)
                        if (cp + 5 < e) {
                            cp += 1; // enabled
                            int ctLen = unchecked((int)ReadBEU32(plain, cp));
                            cp += 4;
                            if (ctLen >= 0 && ctLen < 256 && cp + ctLen + 16 <= e) {
                                cp += ctLen;
                                double hp = ReadBEDouble(plain, cp);
                                double maxHp = ReadBEDouble(plain, cp + 8);
                                if (!double.IsNaN(hp) && !double.IsInfinity(hp) && !double.IsNaN(maxHp) && !double.IsInfinity(maxHp)
                                    && maxHp >= 0 && maxHp < 1e15 && hp > -1e15 && hp < 1e15) {
                                    entRecords[idx].HpRaw = hp;
                                    entRecords[idx].MaxHpRaw = maxHp;
                                }
                            }
                        }
                        break;
                    }
                }
                results.Add(entRecords[idx]);
            }
            return results;
        }

        static string FormatDirectionText(double dx, double dy) {
            string h = Math.Abs(dx) < 1 ? "水平对齐" : (dx > 0 ? string.Format("向右(东) {0:F0} px", dx) : string.Format("向左(西) {0:F0} px", -dx));
            string v = Math.Abs(dy) < 1 ? "垂直对齐" : (dy > 0 ? string.Format("向下 {0:F0} px", dy) : string.Format("向上 {0:F0} px", -dy));
            return h + "，" + v;
        }

        static Dictionary<string, object> FindEntities(string saveDir, string category, string query, string noitaDirOverride, int maxResults) {
            string worldDir = Path.Combine(saveDir, "world");
            string playerPath = Path.Combine(saveDir, "player.xml");
            string wsPath = Path.Combine(saveDir, "world_state.xml");
            string psPath = Path.Combine(worldDir, "world_pixel_scenes.bin");

            var pDoc = LoadXmlShared(playerPath);
            var wsDoc = LoadXmlShared(wsPath);
            int ngPlus = DetectNgPlus(saveDir, wsDoc);

            double px = 0, py = 0, pHp = 0, pMaxHp = 0;
            var tr = pDoc.SelectSingleNode("/Entity/_Transform");
            if (tr != null && tr.Attributes != null) {
                double.TryParse(tr.Attributes["position.x"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out px);
                double.TryParse(tr.Attributes["position.y"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out py);
            }
            var dmg = pDoc.SelectSingleNode("/Entity/DamageModelComponent");
            if (dmg != null && dmg.Attributes != null) {
                double.TryParse(dmg.Attributes["hp"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out pHp);
                double.TryParse(dmg.Attributes["max_hp"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out pMaxHp);
            }
            int playerPw = GetPwFromPixelX(px, ngPlus);

            string noitaDir = FindNoitaInstallDir(noitaDirOverride);
            var zhMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var enMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(noitaDir)) {
                LoadAllTranslations(Path.Combine(noitaDir, @"data\translations\common.csv"), out zhMap, out enMap);
            }

            string catLower = string.IsNullOrWhiteSpace(category) ? "all" : category.Trim().ToLowerInvariant();
            string qLower = string.IsNullOrWhiteSpace(query) ? "" : query.Trim().ToLowerInvariant();
            if (maxResults <= 0) maxResults = 50;

            var matches = new List<ParsedEntityRecord>();
            int filesScanned = 0;
            int totalEntitiesParsed = 0;

            foreach (var ef in Directory.GetFiles(worldDir, "entities_*.bin")) {
                filesScanned++;
                try {
                    var fi = new FileInfo(ef);
                    if (fi.Length <= 56) continue; // empty entity chunk (52 bytes)
                    byte[] plain = FastLZ.ReadCompressedFile(ef);
                    var ents = ParseEntitiesFromBinary(plain, fi.Name, fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss"));
                    totalEntitiesParsed += ents.Count;
                    foreach (var ent in ents) {
                        string cleanKey = (!string.IsNullOrEmpty(ent.Name) && ent.Name.StartsWith("$")) ? ent.Name.Substring(1) : ent.Name;
                        ent.NameZh = (!string.IsNullOrEmpty(cleanKey) && zhMap.ContainsKey(cleanKey)) ? zhMap[cleanKey] : "";
                        if (string.IsNullOrEmpty(ent.NameZh)) {
                            ent.NameZh = !string.IsNullOrEmpty(ent.Name) ? ent.Name : Path.GetFileNameWithoutExtension(ent.FileName);
                        }

                        if (catLower != "all" && ent.Category != catLower) continue;
                        if (!string.IsNullOrEmpty(qLower)) {
                            bool hit = (ent.FileName != null && ent.FileName.ToLowerInvariant().Contains(qLower))
                                    || (ent.Name != null && ent.Name.ToLowerInvariant().Contains(qLower))
                                    || (ent.NameZh != null && ent.NameZh.ToLowerInvariant().Contains(qLower))
                                    || (ent.Tags != null && ent.Tags.ToLowerInvariant().Contains(qLower));
                            if (!hit) continue;
                        }

                        ent.Pw = GetPwFromPixelX(ent.X, ngPlus);
                        ent.PwLabel = FormatPwLabel(ent.Pw);
                        ent.Dx = ent.X - px;
                        ent.Dy = ent.Y - py;
                        ent.Distance = Math.Sqrt(ent.Dx * ent.Dx + ent.Dy * ent.Dy);
                        ent.DirectionText = FormatDirectionText(ent.Dx, ent.Dy);
                        matches.Add(ent);
                    }
                } catch {}
            }

            matches.Sort((a, b) => a.Distance.CompareTo(b.Distance));

            // Also scan world_pixel_scenes.bin for scene matches when query is provided
            var sceneHints = new List<object>();
            if (!string.IsNullOrEmpty(qLower) && File.Exists(psPath)) {
                try {
                    var ps = PixelScenesFile.Load(psPath);
                    string sceneNeedle = qLower.Contains("boss_meat") || qLower.Contains("三眼") ? "meatroom" : qLower;
                    Action<string, List<PixelSceneEntry>> scanPs = (listName, list) => {
                        foreach (var e in list) {
                            if ((e.Mat != null && e.Mat.ToLowerInvariant().Contains(sceneNeedle))
                                || (e.Bg != null && e.Bg.ToLowerInvariant().Contains(sceneNeedle))) {
                                double sx = e.X, sy = e.Y;
                                if (e.Mat != null && e.Mat.EndsWith("meatroom.png", StringComparison.OrdinalIgnoreCase)) {
                                    sx += 256; sy += 258; // exact spawn_essence offset in meatroom.png
                                }
                                double dx = sx - px, dy = sy - py;
                                sceneHints.Add(new Dictionary<string, object> {
                                    { "list", listName },
                                    { "mat", e.Mat },
                                    { "sceneX", e.X },
                                    { "sceneY", e.Y },
                                    { "spawnX", sx },
                                    { "spawnY", sy },
                                    { "pw", GetPwFromPixelX(sx, ngPlus) },
                                    { "pwLabel", FormatPwLabel(GetPwFromPixelX(sx, ngPlus)) },
                                    { "dx", Math.Round(dx, 2) },
                                    { "dy", Math.Round(dy, 2) },
                                    { "distance", Math.Round(Math.Sqrt(dx * dx + dy * dy), 1) },
                                    { "directionText", FormatDirectionText(dx, dy) }
                                });
                            }
                        }
                    };
                    scanPs("placed", ps.Placed);
                    scanPs("pending", ps.Pending);
                } catch {}
            }

            // Boss meat kill flag status
            string bossMeatDeadGlobal = "0";
            foreach (XmlNode n in wsDoc.SelectNodes("//WorldStateComponent/lua_globals/E")) {
                if (n.Attributes["key"] != null && n.Attributes["key"].Value == "BOSS_MEAT_DEAD")
                    bossMeatDeadGlobal = n.Attributes["value"].Value;
            }
            bool bossMeatPersistentFlag = File.Exists(Path.Combine(saveDir, @"persistent\flags\miniboss_meat"));

            var outItems = new List<object>();
            foreach (var m in matches.Take(maxResults)) {
                outItems.Add(new Dictionary<string, object> {
                    { "nameZh", m.NameZh },
                    { "name", m.Name },
                    { "fileName", m.FileName },
                    { "tags", m.Tags },
                    { "category", m.Category },
                    { "x", Math.Round(m.X, 2) },
                    { "y", Math.Round(m.Y, 2) },
                    { "pw", m.Pw },
                    { "pwLabel", m.PwLabel },
                    { "dx", Math.Round(m.Dx, 2) },
                    { "dy", Math.Round(m.Dy, 2) },
                    { "distance", Math.Round(m.Distance, 1) },
                    { "directionText", m.DirectionText },
                    { "hpDisplay", m.HpRaw.HasValue ? (object)Math.Round(m.HpRaw.Value * 25.0, 1) : null },
                    { "maxHpDisplay", m.MaxHpRaw.HasValue ? (object)Math.Round(m.MaxHpRaw.Value * 25.0, 1) : null },
                    { "sourceFile", m.SourceFile },
                    { "sourceTime", m.SourceTime }
                });
            }

            return new Dictionary<string, object> {
                { "saveDir", saveDir },
                { "category", catLower },
                { "query", query ?? "" },
                { "ngPlus", ngPlus },
                { "filesScanned", filesScanned },
                { "totalEntitiesParsed", totalEntitiesParsed },
                { "matchedTotal", matches.Count },
                { "player", new Dictionary<string, object> {
                    { "x", Math.Round(px, 2) },
                    { "y", Math.Round(py, 2) },
                    { "pw", playerPw },
                    { "pwLabel", FormatPwLabel(playerPw) },
                    { "hpDisplay", Math.Round(pHp * 25.0, 1) },
                    { "maxHpDisplay", Math.Round(pMaxHp * 25.0, 1) },
                    { "savedAt", File.GetLastWriteTime(playerPath).ToString("yyyy-MM-dd HH:mm:ss") }
                }},
                { "bossMeatFlags", new Dictionary<string, object> {
                    { "BOSS_MEAT_DEAD", bossMeatDeadGlobal },
                    { "persistent_miniboss_meat", bossMeatPersistentFlag }
                }},
                { "sceneHints", sceneHints },
                { "entities", outItems }
            };
        }

        static Color GetMaterialFallbackColor(string matName) {
            if (string.IsNullOrEmpty(matName) || matName == "air") return Color.FromArgb(255, 16, 18, 24);
            string m = matName.ToLowerInvariant();
            if (m.Contains("meat") || m.Contains("flesh")) return Color.FromArgb(255, 148, 52, 58);
            if (m.Contains("blood")) return Color.FromArgb(255, 165, 24, 30);
            if (m.Contains("lava")) return Color.FromArgb(255, 255, 105, 20);
            if (m.Contains("acid")) return Color.FromArgb(255, 95, 230, 50);
            if (m.Contains("water") || m.Contains("swamp") || m.Contains("peat")) return Color.FromArgb(255, 45, 105, 165);
            if (m.Contains("gold")) return Color.FromArgb(255, 235, 195, 45);
            if (m.Contains("steel") || m.Contains("metal")) return Color.FromArgb(255, 105, 118, 130);
            if (m.Contains("brick") || m.Contains("temple")) return Color.FromArgb(255, 128, 118, 138);
            if (m.Contains("rock") || m.Contains("stone") || m.Contains("concrete")) return Color.FromArgb(255, 84, 78, 88);
            if (m.Contains("sand") || m.Contains("soil") || m.Contains("dirt")) return Color.FromArgb(255, 125, 102, 74);
            if (m.Contains("bone")) return Color.FromArgb(255, 200, 192, 175);
            if (m.Contains("magic") || m.Contains("poly")) return Color.FromArgb(255, 195, 75, 210);
            // Deterministic muted hash color for other solid materials
            int h = m.GetHashCode();
            return Color.FromArgb(255, 70 + (Math.Abs(h) % 90), 65 + (Math.Abs(h >> 8) % 90), 75 + (Math.Abs(h >> 16) % 90));
        }

        static Dictionary<string, object> ExportMap(
            string saveDir, string outHtmlPath, string outPngPath,
            double centerX, double centerY, int radiusChunks,
            string category, string query, string noitaDirOverride,
            double markerX, double markerY, string markerLabel)
        {
            string worldDir = Path.Combine(saveDir, "world");
            var entData = FindEntities(saveDir, category, query, noitaDirOverride, 200);
            var playerObj = (Dictionary<string, object>)entData["player"];
            double px = Convert.ToDouble(playerObj["x"]);
            double py = Convert.ToDouble(playerObj["y"]);

            if (double.IsNaN(centerX)) centerX = px;
            if (double.IsNaN(centerY)) centerY = py;
            if (radiusChunks <= 0) radiusChunks = 3;
            if (radiusChunks > 8) radiusChunks = 8;

            int ccx = (int)Math.Floor(centerX / 512.0);
            int ccy = (int)Math.Floor(centerY / 512.0);
            int minCx = ccx - radiusChunks;
            int maxCx = ccx + radiusChunks;
            int minCy = ccy - radiusChunks;
            int maxCy = ccy + radiusChunks;

            int scale = 2; // 256x256 px per 512x512 chunk -> sharp & compact
            int tilePx = 512 / scale;
            int imgW = (maxCx - minCx + 1) * tilePx;
            int imgH = (maxCy - minCy + 1) * tilePx;
            int chunksRendered = 0;

            string terrainPngPath = outPngPath;
            string parentDir = Path.GetDirectoryName(outHtmlPath);
            if (!string.IsNullOrEmpty(parentDir) && !Directory.Exists(parentDir)) Directory.CreateDirectory(parentDir);

            // Render actual terrain layer from world_*.png_petri
            byte[] terrainPngBytes;
            using (var bmp = new Bitmap(imgW, imgH, PixelFormat.Format32bppArgb)) {
                using (var g = Graphics.FromImage(bmp)) {
                    g.Clear(Color.FromArgb(255, 10, 12, 16));
                }

                for (int cy = minCy; cy <= maxCy; cy++) {
                    for (int cx = minCx; cx <= maxCx; cx++) {
                        string cf = Path.Combine(worldDir, string.Format("world_{0}_{1}.png_petri", cx * 512, cy * 512));
                        if (!File.Exists(cf)) continue;
                        try {
                            byte[] plain = FastLZ.ReadCompressedFile(cf);
                            var r = new BeReader(plain);
                            uint ver = r.ReadUInt32();
                            uint w = r.ReadUInt32();
                            uint h = r.ReadUInt32();
                            if (ver != 24 || w != 512 || h != 512) continue;

                            int matOffset = r.Pos;
                            r.Pos += 512 * 512;
                            int matCount = (int)r.ReadUInt32();
                            var matColors = new Color[matCount];
                            for (int i = 0; i < matCount; i++) {
                                matColors[i] = GetMaterialFallbackColor(r.ReadString());
                            }
                            int customCount = (int)r.ReadUInt32();
                            var customColors = new uint[customCount];
                            for (int i = 0; i < customCount; i++) customColors[i] = r.ReadUInt32();

                            // Build full custom color index map
                            var ccIndex = new int[512 * 512];
                            int ci = 0;
                            for (int i = 0; i < 512 * 512; i++) {
                                if ((plain[matOffset + i] & 0x80) != 0 && ci < customCount) ccIndex[i] = ci++;
                                else ccIndex[i] = -1;
                            }

                            int ox = (cx - minCx) * tilePx;
                            int oy = (cy - minCy) * tilePx;
                            for (int py0 = 0; py0 < 512; py0 += scale) {
                                int dstY = oy + (py0 / scale);
                                for (int px0 = 0; px0 < 512; px0 += scale) {
                                    int idx = py0 * 512 + px0;
                                    byte mb = plain[matOffset + idx];
                                    Color col;
                                    if ((mb & 0x80) != 0 && ccIndex[idx] >= 0) {
                                        uint abgr = customColors[ccIndex[idx]];
                                        int cr = (int)(abgr & 0xFF);
                                        int cg = (int)((abgr >> 8) & 0xFF);
                                        int cb = (int)((abgr >> 16) & 0xFF);
                                        col = Color.FromArgb(255, cr, cg, cb);
                                    } else {
                                        int mi = mb & 0x7F;
                                        col = (mi < matCount) ? matColors[mi] : Color.FromArgb(255, 60, 60, 70);
                                    }
                                    bmp.SetPixel(ox + (px0 / scale), dstY, col);
                                }
                            }
                            chunksRendered++;
                        } catch {}
                    }
                }

                // Save pure terrain bytes for HTML independent terrain layer
                using (var ms = new MemoryStream()) {
                    bmp.Save(ms, ImageFormat.Png);
                    terrainPngBytes = ms.ToArray();
                }

                // Composite annotated PNG for direct image viewing (terrain + grid + player + target/entities)
                if (!string.IsNullOrEmpty(terrainPngPath)) {
                    using (var g = Graphics.FromImage(bmp)) {
                        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                        using (var gridPen = new Pen(Color.FromArgb(70, 120, 170, 220), 1))
                        using (var font = new Font("Consolas", 10, FontStyle.Bold))
                        using (var txtBrush = new SolidBrush(Color.FromArgb(220, 220, 235, 255))) {
                            for (int gx = 0; gx <= (maxCx - minCx + 1); gx++) {
                                g.DrawLine(gridPen, gx * tilePx, 0, gx * tilePx, imgH);
                                if (gx < (maxCx - minCx + 1))
                                    g.DrawString("X=" + ((minCx + gx) * 512), font, txtBrush, gx * tilePx + 4, 4);
                            }
                            for (int gy = 0; gy <= (maxCy - minCy + 1); gy++) {
                                g.DrawLine(gridPen, 0, gy * tilePx, imgW, gy * tilePx);
                                if (gy < (maxCy - minCy + 1))
                                    g.DrawString("Y=" + ((minCy + gy) * 512), font, txtBrush, 4, gy * tilePx + 18);
                            }

                            Func<double, float> toImgX = (wx) => (float)((wx - minCx * 512.0) / scale);
                            Func<double, float> toImgY = (wy) => (float)((wy - minCy * 512.0) / scale);

                            // Draw matched entities inside bounds
                            var ents = (List<object>)entData["entities"];
                            using (var eBrush = new SolidBrush(Color.FromArgb(230, 255, 196, 40)))
                            using (var bBrush = new SolidBrush(Color.FromArgb(240, 255, 60, 80))) {
                                foreach (Dictionary<string, object> eo in ents) {
                                    double ex = Convert.ToDouble(eo["x"]), ey = Convert.ToDouble(eo["y"]);
                                    float ix = toImgX(ex), iy = toImgY(ey);
                                    if (ix < 0 || ix >= imgW || iy < 0 || iy >= imgH) continue;
                                    bool isBoss = (string)eo["category"] == "boss";
                                    float rad = isBoss ? 8f : 4f;
                                    g.FillEllipse(isBoss ? bBrush : eBrush, ix - rad, iy - rad, rad * 2, rad * 2);
                                }
                            }

                            // Draw explicit target marker (e.g., Meatroom Arena / Boss spawn)
                            if (!double.IsNaN(markerX) && !double.IsNaN(markerY)) {
                                float mx = toImgX(markerX), my = toImgY(markerY);
                                float plx = toImgX(px), ply = toImgY(py);
                                using (var dashPen = new Pen(Color.FromArgb(220, 255, 80, 120), 2)) {
                                    dashPen.DashStyle = System.Drawing.Drawing2D.DashStyle.Dash;
                                    g.DrawLine(dashPen, plx, ply, mx, my);
                                }
                                using (var mPen = new Pen(Color.FromArgb(255, 255, 60, 90), 3))
                                using (var mBrush = new SolidBrush(Color.FromArgb(255, 255, 90, 120))) {
                                    g.DrawEllipse(mPen, mx - 14, my - 14, 28, 28);
                                    g.FillEllipse(mBrush, mx - 5, my - 5, 10, 10);
                                    g.DrawString(string.Format("{0} ({1:F0},{2:F0})", markerLabel, markerX, markerY), font, mBrush, mx + 16, my - 8);
                                }
                            }

                            // Draw Player marker
                            {
                                float plx = toImgX(px), ply = toImgY(py);
                                using (var pPen = new Pen(Color.FromArgb(255, 0, 235, 255), 3))
                                using (var pBrush = new SolidBrush(Color.FromArgb(255, 0, 235, 255))) {
                                    g.DrawEllipse(pPen, plx - 10, ply - 10, 20, 20);
                                    g.FillEllipse(pBrush, plx - 4, ply - 4, 8, 8);
                                    g.DrawString(string.Format("PLAYER ({0:F0},{1:F0})", px, py), font, pBrush, plx + 12, ply - 14);
                                }
                            }
                        }
                    }
                    bmp.Save(terrainPngPath, ImageFormat.Png);
                }
            }

            // Generate interactive dual-layer HTML map (independent terrain layer + entity layer + grid layer)
            if (!string.IsNullOrEmpty(outHtmlPath)) {
                string b64 = Convert.ToBase64String(terrainPngBytes);
                string entsJson = JsonUtil.Serialize(entData["entities"]);
                string markerJson = (!double.IsNaN(markerX) && !double.IsNaN(markerY))
                    ? JsonUtil.Serialize(new Dictionary<string, object> { { "x", markerX }, { "y", markerY }, { "label", markerLabel ?? "Target" } })
                    : "null";

                var sb = new StringBuilder();
                sb.AppendLine("<!DOCTYPE html><html lang=\"zh-CN\"><head><meta charset=\"UTF-8\"><title>Noita 实际存档二维地图（独立地形/实体图层）</title>");
                sb.AppendLine("<style>body{margin:0;background:#0b0e14;color:#e6edf3;font-family:'Segoe UI',sans-serif;overflow:hidden}");
                sb.AppendLine("#bar{position:fixed;top:0;left:0;right:0;z-index:20;background:rgba(16,20,28,.92);padding:8px 14px;border-bottom:1px solid #2b3445;display:flex;gap:14px;align-items:center;font-size:13px}");
                sb.AppendLine("#wrap{position:fixed;top:42px;left:0;right:0;bottom:0;overflow:auto;cursor:grab}");
                sb.AppendLine("#stage{position:relative;transform-origin:0 0}");
                sb.AppendLine("#terrainLayer,#entityLayer{position:absolute;top:0;left:0}");
                sb.AppendLine("#tip{position:fixed;pointer-events:none;background:rgba(12,16,24,.94);border:1px solid #4cc9f0;padding:6px 10px;border-radius:6px;font-size:12px;display:none;z-index:30;white-space:pre}");
                sb.AppendLine("label{cursor:pointer;user-select:none} .badge{padding:2px 8px;border-radius:10px;background:#1f2937;color:#7dd3fc}</style></head><body>");
                sb.AppendLine("<div id=\"bar\"><strong>Noita 存档二维地图</strong>");
                sb.AppendLine("<label><input type=\"checkbox\" id=\"chkTerrain\" checked> 地形图层</label>");
                sb.AppendLine("<label><input type=\"checkbox\" id=\"chkEntity\" checked> 实体图层</label>");
                sb.AppendLine("<label><input type=\"checkbox\" id=\"chkGrid\" checked> 区块网格</label>");
                sb.AppendLine("<button id=\"btnIn\">放大+</button><button id=\"btnOut\">缩小-</button><button id=\"btnReset\">重置</button>");
                sb.AppendLine("<span class=\"badge\" id=\"coords\">坐标: -</span></div>");
                sb.AppendLine("<div id=\"wrap\"><div id=\"stage\">");
                sb.AppendFormat("<img id=\"terrainLayer\" src=\"data:image/png;base64,{0}\" width=\"{1}\" height=\"{2}\"/>\n", b64, imgW, imgH);
                sb.AppendFormat("<canvas id=\"entityLayer\" width=\"{0}\" height=\"{1}\"></canvas>\n", imgW, imgH);
                sb.AppendLine("</div></div><div id=\"tip\"></div><script>");
                sb.AppendFormat("const MIN_X={0}, MIN_Y={1}, SCALE={2}, W={3}, H={4}, TILE={5};\n", minCx * 512, minCy * 512, scale, imgW, imgH, tilePx);
                sb.AppendFormat("const PLAYER={{x:{0},y:{1}}}; const MARKER={2}; const ENTITIES={3};\n",
                    px.ToString("0.##", CultureInfo.InvariantCulture), py.ToString("0.##", CultureInfo.InvariantCulture), markerJson, entsJson);
                sb.AppendLine(@"
const stage=document.getElementById('stage'), terrain=document.getElementById('terrainLayer'), cv=document.getElementById('entityLayer'), ctx=cv.getContext('2d'), tip=document.getElementById('tip');
let zoom=1; stage.style.width=W+'px'; stage.style.height=H+'px';
const toX=x=>(x-MIN_X)/SCALE, toY=y=>(y-MIN_Y)/SCALE;
function draw(){
  ctx.clearRect(0,0,W,H);
  if(document.getElementById('chkGrid').checked){
    ctx.strokeStyle='rgba(120,170,220,0.28)'; ctx.fillStyle='rgba(200,225,255,0.75)'; ctx.font='11px Consolas';
    for(let x=0;x<=W;x+=TILE){ ctx.beginPath(); ctx.moveTo(x,0); ctx.lineTo(x,H); ctx.stroke(); ctx.fillText('X='+(MIN_X+x*SCALE),x+3,12); }
    for(let y=0;y<=H;y+=TILE){ ctx.beginPath(); ctx.moveTo(0,y); ctx.lineTo(W,y); ctx.stroke(); ctx.fillText('Y='+(MIN_Y+y*SCALE),3,y+24); }
  }
  if(!document.getElementById('chkEntity').checked) return;
  for(const e of ENTITIES){
    const ix=toX(e.x), iy=toY(e.y);
    if(ix<0||ix>W||iy<0||iy>H) continue;
    ctx.fillStyle = e.category==='boss'?'#ff3b5c':(e.category==='wand'?'#c084fc':(e.category==='item'?'#34d399':'#fbbf24'));
    ctx.beginPath(); ctx.arc(ix,iy,e.category==='boss'?7:4,0,Math.PI*2); ctx.fill();
  }
  const plx=toX(PLAYER.x), ply=toY(PLAYER.y);
  if(MARKER){
    const mx=toX(MARKER.x), my=toY(MARKER.y);
    ctx.save(); ctx.setLineDash([6,4]); ctx.strokeStyle='#ff5078'; ctx.lineWidth=2;
    ctx.beginPath(); ctx.moveTo(plx,ply); ctx.lineTo(mx,my); ctx.stroke(); ctx.restore();
    ctx.strokeStyle='#ff3b5c'; ctx.lineWidth=3; ctx.beginPath(); ctx.arc(mx,my,14,0,Math.PI*2); ctx.stroke();
    ctx.fillStyle='#ff5078'; ctx.beginPath(); ctx.arc(mx,my,5,0,Math.PI*2); ctx.fill();
    ctx.font='bold 13px Segoe UI'; ctx.fillText(MARKER.label+' ('+Math.round(MARKER.x)+','+Math.round(MARKER.y)+')',mx+18,my+4);
  }
  ctx.strokeStyle='#00ebff'; ctx.lineWidth=3; ctx.beginPath(); ctx.arc(plx,ply,10,0,Math.PI*2); ctx.stroke();
  ctx.fillStyle='#00ebff'; ctx.beginPath(); ctx.arc(plx,ply,4,0,Math.PI*2); ctx.fill();
  ctx.font='bold 13px Segoe UI'; ctx.fillText('PLAYER ('+Math.round(PLAYER.x)+','+Math.round(PLAYER.y)+')',plx+14,ply-10);
}
document.getElementById('chkTerrain').onchange=e=>terrain.style.display=e.target.checked?'block':'none';
document.getElementById('chkEntity').onchange=draw; document.getElementById('chkGrid').onchange=draw;
document.getElementById('btnIn').onclick=()=>{zoom=Math.min(4,zoom*1.25);stage.style.transform='scale('+zoom+')';};
document.getElementById('btnOut').onclick=()=>{zoom=Math.max(0.3,zoom/1.25);stage.style.transform='scale('+zoom+')';};
document.getElementById('btnReset').onclick=()=>{zoom=1;stage.style.transform='scale(1)';};
cv.onmousemove=ev=>{
  const rect=cv.getBoundingClientRect(), ix=(ev.clientX-rect.left)/zoom, iy=(ev.clientY-rect.top)/zoom;
  const wx=Math.round(MIN_X+ix*SCALE), wy=Math.round(MIN_Y+iy*SCALE);
  document.getElementById('coords').textContent='坐标: X='+wx+', Y='+wy;
  let hit=null;
  for(const e of ENTITIES){ if(Math.hypot(toX(e.x)-ix,toY(e.y)-iy)<10){ hit=e; break; } }
  if(hit){ tip.style.display='block'; tip.style.left=(ev.clientX+14)+'px'; tip.style.top=(ev.clientY+14)+'px';
    tip.textContent=hit.nameZh+' ['+hit.category+']\n坐标: ('+hit.x+', '+hit.y+')\n距离: '+hit.directionText+(hit.hpDisplay!=null?('\nHP: '+hit.hpDisplay+'/'+hit.maxHpDisplay):'');
  } else tip.style.display='none';
};
draw();
</script></body></html>");
                File.WriteAllText(outHtmlPath, sb.ToString(), new UTF8Encoding(false));
            }

            return new Dictionary<string, object> {
                { "htmlPath", outHtmlPath },
                { "pngPath", terrainPngPath },
                { "chunksRendered", chunksRendered },
                { "imageWidth", imgW },
                { "imageHeight", imgH },
                { "worldBounds", new Dictionary<string, object> {
                    { "minX", minCx * 512 }, { "maxX", (maxCx + 1) * 512 },
                    { "minY", minCy * 512 }, { "maxY", (maxCy + 1) * 512 }
                }}
            };
        }

        static Dictionary<string, object> ResetSingleChunk(string saveDir, int cx, int cy, bool dryRun) {
            string worldDir = Path.Combine(saveDir, "world");
            string playerPath = Path.Combine(saveDir, "player.xml");
            string psPath = Path.Combine(worldDir, "world_pixel_scenes.bin");

            var pDoc = LoadXmlShared(playerPath);
            double px = 0, py = 0;
            var tr = pDoc.SelectSingleNode("/Entity/_Transform");
            if (tr != null && tr.Attributes != null) {
                double.TryParse(tr.Attributes["position.x"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out px);
                double.TryParse(tr.Attributes["position.y"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out py);
            }
            int pcx = (int)Math.Floor(px / 512.0);
            int pcy = (int)Math.Floor(py / 512.0);
            if (pcx == cx && pcy == cy) {
                throw new Exception(string.Format("安全拦截：玩家当前正位于目标区块 ({0}, {1}) 内，请先稍微移出该区块并保存退出。", cx, cy));
            }

            int xMin = cx * 512, xMax = xMin + 512;
            int yMin = cy * 512, yMax = yMin + 512;
            int id = cy * 2000 + cx;

            var targetFiles = new[] {
                Path.Combine(worldDir, string.Format("world_{0}_{1}.png_petri", xMin, yMin)),
                Path.Combine(worldDir, string.Format("area_{0}.bin", id)),
                Path.Combine(worldDir, string.Format("entities_{0}.bin", id))
            }.Where(File.Exists).ToList();

            var autosaves = new[] { ".autosave_world_pixel_scenes", ".autosave_player", ".autosave_world_state" }
                .Select(fn => Path.Combine(worldDir, fn))
                .Where(File.Exists)
                .ToList();

            var removedScenes = new List<string>();
            PixelScenesFile psFile = null;
            if (File.Exists(psPath)) {
                psFile = PixelScenesFile.Load(psPath);
                var newPlaced = new List<PixelSceneEntry>();
                var newPending = new List<PixelSceneEntry>();
                foreach (var e in psFile.Placed) {
                    if (e.X >= xMin && e.X < xMax && e.Y >= yMin && e.Y < yMax) {
                        removedScenes.Add("placed:" + (string.IsNullOrEmpty(e.Mat) ? e.Pad2 : e.Mat) + "@" + e.X + "," + e.Y);
                        if (e.IsSpliced || !string.IsNullOrEmpty(e.Pad2)) newPending.Add(e);
                    } else newPlaced.Add(e);
                }
                foreach (var e in psFile.Pending) {
                    if (e.X >= xMin && e.X < xMax && e.Y >= yMin && e.Y < yMax && !e.IsSpliced) {
                        removedScenes.Add("pending:" + e.Mat + "@" + e.X + "," + e.Y);
                    } else newPending.Add(e);
                }
                psFile.Placed = newPlaced;
                psFile.Pending = newPending;
            }

            if (!dryRun) {
                foreach (var f in targetFiles) File.Delete(f);
                if (psFile != null) psFile.Save(psPath);
                foreach (var af in autosaves) File.Delete(af);
            }

            return new Dictionary<string, object> {
                { "dryRun", dryRun },
                { "cx", cx }, { "cy", cy }, { "id", id },
                { "filesRemoved", targetFiles.Select(Path.GetFileName).ToList() },
                { "scenesReset", removedScenes },
                { "autosavesCleared", autosaves.Select(Path.GetFileName).ToList() }
            };
        }

        static HashSet<int> ParsePwList(string csv) {
            var set = new HashSet<int>();
            foreach (var part in csv.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)) {
                set.Add(int.Parse(part.Trim()));
            }
            return set;
        }

        static int Main(string[] args) {
            try { Console.OutputEncoding = Encoding.UTF8; } catch {}
            try {
                if (args.Length < 2) {
                    Console.Error.WriteLine("Usage: NoitaWorldTool.exe <analyze|reset|verify> ...");
                    return 2;
                }
                string cmd = args[0].ToLowerInvariant();
                if (cmd == "analyze") {
                    var res = AnalyzeSave(args[1]);
                    Console.WriteLine(JsonUtil.Serialize(res));
                    return 0;
                } else if (cmd == "reset") {
                    string saveDir = args[1];
                    HashSet<int> pws = new HashSet<int>();
                    string mode = "full";
                    bool dryRun = false;
                    for (int i = 2; i < args.Length; i++) {
                        if (args[i] == "--pws" && i + 1 < args.Length) pws = ParsePwList(args[++i]);
                        else if (args[i] == "--mode" && i + 1 < args.Length) mode = args[++i].ToLowerInvariant();
                        else if (args[i] == "--dry-run") dryRun = true;
                    }
                    if (pws.Count == 0) throw new Exception("未指定目标平行世界 (--pws)");
                    var res = ResetWorlds(saveDir, pws, mode, dryRun);
                    Console.WriteLine(JsonUtil.Serialize(res));
                    return 0;
                } else if (cmd == "verify") {
                    if (args.Length < 3) throw new Exception("verify 需要 <beforeDir> <afterDir> --pws <csv>");
                    string beforeDir = args[1];
                    string afterDir = args[2];
                    HashSet<int> pws = new HashSet<int>();
                    for (int i = 3; i < args.Length; i++) {
                        if (args[i] == "--pws" && i + 1 < args.Length) pws = ParsePwList(args[++i]);
                    }
                    var res = VerifySaves(beforeDir, afterDir, pws);
                    Console.WriteLine(JsonUtil.Serialize(res));
                    return (bool)res["allPassed"] ? 0 : 1;
                } else {
                    Console.Error.WriteLine("Unknown command: " + cmd);
                    return 2;
                }
            } catch (Exception ex) {
                Console.Error.WriteLine("ERROR: " + ex.Message);
                return 1;
            }
        }
    }
}

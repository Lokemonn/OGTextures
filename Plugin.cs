using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace OGTextures
{
    // Lädt Texture-Packs (.pack = ZIP mit DDS-Dateien) und schreibt sie in die Texturen des Spiels.
    // "Ordner/name.dds" = Ebene "name" im Textur-Array "Ordner"; "name.dds" ohne Ordner = einzelne Textur "name".
    // Welche Ebene im Array zu "name" gehört, wird per Bildvergleich herausgefunden, weil sich die Nummern
    // mit jedem Spiel-Update ändern. Rein optisch und nur bei dir, nichts geht ans Netzwerk.
    [BepInPlugin("ogtextures.loader", "OG Textures", "1.0.0")]
    public class Plugin : BaseUnityPlugin
    {
        internal static ManualLogSource Log;

        private ConfigEntry<bool> active;
        private ConfigEntry<string> overrides;
        private ConfigEntry<float> minScore;
        private ConfigEntry<KeyCode> keyToggle, keyReload;

        private string packDir;

        private class PackTex
        {
            public string Array;   // null = einzelne Textur
            public string Name;
            public Texture2D Tex;
        }

        // Eine überschriebene Stelle: Array-Ebene oder einzelne Textur, mit Sicherung des Originals.
        private class Patch
        {
            public Texture Target;
            public int Element;
            public Texture2D Backup;
            public PackTex Src;
        }

        private readonly List<PackTex> pack = new List<PackTex>();
        private readonly List<Patch> patches = new List<Patch>();
        private readonly Dictionary<(Material, string), Texture> swapped = new Dictionary<(Material, string), Texture>();
        private readonly HashSet<int> doneTargets = new HashSet<int>();
        private bool applied;

        private void Awake()
        {
            Log = Logger;
            active = Config.Bind("Allgemein", "Aktiv", true, "OG-Texturen anzeigen (Strg + Taste schaltet um).");
            minScore = Config.Bind("Allgemein", "MindestAehnlichkeit", 0.35f,
                "Wie ähnlich (0..1) eine Array-Ebene der Pack-Textur sein muss, damit sie ersetzt wird.");
            overrides = Config.Bind("Allgemein", "FesteZuordnung", "",
                "Optional, falls der Bildvergleich daneben liegt: name=Ebene, z.B. forestatlas=4;stump=9");
            keyToggle = Config.Bind("Strg-Tasten", "Umschalten", KeyCode.O, "Strg + diese Taste: OG-Texturen an/aus");
            keyReload = Config.Bind("Strg-Tasten", "NeuLaden", KeyCode.L, "Strg + diese Taste: Packs neu laden");

            packDir = Path.Combine(Paths.ConfigPath, "OGTextures");
            Directory.CreateDirectory(packDir);

            LoadPacks();
            SceneManager.sceneLoaded += (s, m) => StartCoroutine(ApplySoon());
            StartCoroutine(ApplySoon());
            Log.LogInfo($"OG Textures geladen. Pack-Ordner: {packDir}");
        }

        private void Update()
        {
            bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
            if (!ctrl) return;
            if (Input.GetKeyDown(keyToggle.Value))
            {
                active.Value = !active.Value;
                if (active.Value) ApplyAll(); else RestoreAll();
                Log.LogInfo("OG-Texturen " + (active.Value ? "an" : "aus"));
            }
            if (Input.GetKeyDown(keyReload.Value))
            {
                RestoreAll();
                foreach (var p in pack) if (p.Tex != null) Destroy(p.Tex);
                pack.Clear();
                LoadPacks();
                if (active.Value) ApplyAll();
            }
        }

        // Zonen laden nach und nach; mehrmals anwenden fängt Nachzügler ein (schon Ersetztes wird übersprungen).
        private IEnumerator ApplySoon()
        {
            yield return new WaitForSeconds(2f);
            if (active.Value) ApplyAll();
            yield return new WaitForSeconds(5f);
            if (active.Value) ApplyAll();
        }

        // ---------------------------------------------------------------- Packs lesen

        // Zuerst die in die DLL eingebauten OG-Texturen, danach Packs aus dem Ordner (die gewinnen bei gleichem Namen).
        private void LoadPacks()
        {
            int count = 0;
            using (var res = typeof(Plugin).Assembly.GetManifestResourceStream("OGTextures.textures.pack"))
            {
                if (res != null) { LoadZip(res, "eingebaut"); count++; }
            }
            var files = Directory.GetFiles(packDir, "*.pack").Concat(Directory.GetFiles(packDir, "*.zip")).OrderBy(f => f).ToList();
            foreach (var file in files)
            {
                using (var fs = File.OpenRead(file)) LoadZip(fs, Path.GetFileName(file));
                count++;
            }
            Log.LogInfo($"{pack.Count} Texturen aus {count} Pack(s) geladen.");
        }

        private void LoadZip(Stream stream, string label)
        {
            {
                try
                {
                    using (var zip = new ZipArchive(stream, ZipArchiveMode.Read))
                    {
                        foreach (var e in zip.Entries)
                        {
                            if (!e.FullName.EndsWith(".dds", StringComparison.OrdinalIgnoreCase)) continue;
                            byte[] data;
                            using (var s = e.Open())
                            using (var ms = new MemoryStream())
                            {
                                s.CopyTo(ms);
                                data = ms.ToArray();
                            }
                            var path = e.FullName.Replace('\\', '/');
                            int slash = path.LastIndexOf('/');
                            var arr = slash > 0 ? path.Substring(0, slash) : null;
                            if (arr != null && arr.Contains('/')) arr = arr.Substring(arr.LastIndexOf('/') + 1);
                            var name = Path.GetFileNameWithoutExtension(path);
                            var tex = Dds.Load(data, name);
                            if (tex == null) { Log.LogWarning($"{label}: {path} ist kein unterstütztes DDS"); continue; }
                            // Gleicher Name in einem späteren Pack ersetzt den früheren.
                            pack.RemoveAll(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && string.Equals(p.Array, arr, StringComparison.OrdinalIgnoreCase));
                            pack.Add(new PackTex { Array = arr, Name = name, Tex = tex });
                        }
                    }
                    Log.LogInfo($"Pack gelesen: {label}");
                }
                catch (Exception ex) { Log.LogError($"Pack {label} kaputt: {ex.Message}"); }
            }
        }

        // ---------------------------------------------------------------- Anwenden

        private void ApplyAll()
        {
            if (pack.Count == 0) return;
            int n = 0;
            foreach (var group in pack.Where(p => p.Array != null).GroupBy(p => p.Array, StringComparer.OrdinalIgnoreCase))
            {
                var arrays = Resources.FindObjectsOfTypeAll<Texture2DArray>()
                    .Where(a => a != null && a.name.Equals(group.Key, StringComparison.OrdinalIgnoreCase)).ToList();
                if (arrays.Count == 0) { if (!applied) Log.LogInfo($"Array {group.Key} (noch) nicht im Speicher."); continue; }
                foreach (var arr in arrays) n += ApplyArray(arr, group.ToList());
            }
            foreach (var single in pack.Where(p => p.Array == null)) n += ApplySingle(single);
            applied = true;
            if (n > 0) Log.LogInfo($"{n} Texturen ersetzt.");
        }

        private int ApplyArray(Texture2DArray arr, List<PackTex> items)
        {
            int key = arr.GetInstanceID();
            if (doneTargets.Contains(key)) return 0;
            doneTargets.Add(key);

            var fits = new List<PackTex>();
            foreach (var it in items)
            {
                if (it.Tex.width != arr.width || it.Tex.height != arr.height)
                    Log.LogWarning($"{it.Name}: {it.Tex.width}x{it.Tex.height} passt nicht zu {arr.name} ({arr.width}x{arr.height})");
                else if (Dds.BlockBytes(it.Tex.format) != Dds.BlockBytes(arr.format) || Dds.BlockBytes(arr.format) == 0)
                    Log.LogWarning($"{it.Name}: Format {it.Tex.format} passt nicht zu {arr.name} ({arr.format})");
                else fits.Add(it);
            }
            if (fits.Count == 0) return 0;

            LogSliceMaterials(arr);
            var map = MatchSlices(arr, fits);
            int n = 0;
            foreach (var kv in map)
            {
                var it = kv.Key;
                int slice = kv.Value;
                var backup = new Texture2D(arr.width, arr.height, arr.format, arr.mipmapCount, false);
                backup.Apply(false, false);
                for (int m = 0; m < arr.mipmapCount; m++) Graphics.CopyTexture(arr, slice, m, backup, 0, m);
                var p = new Patch { Target = arr, Element = slice, Backup = backup, Src = it };
                patches.Add(p);
                Write(p);
                n++;
                Log.LogInfo($"{arr.name} Ebene {slice} <- {it.Name}");
            }
            return n;
        }

        // Ordnet jeder Pack-Textur die ähnlichste Array-Ebene zu (jede Ebene höchstens einmal).
        private Dictionary<PackTex, int> MatchSlices(Texture2DArray arr, List<PackTex> items)
        {
            var result = new Dictionary<PackTex, int>();
            var fixedMap = ParseOverrides();
            var taken = new HashSet<int>();
            foreach (var it in items)
            {
                if (fixedMap.TryGetValue(it.Name, out int s) && s >= 0 && s < arr.depth)
                {
                    result[it] = s;
                    taken.Add(s);
                    Log.LogInfo($"{it.Name}: feste Zuordnung Ebene {s}");
                }
            }
            var rest = items.Where(i => !result.ContainsKey(i)).ToList();
            if (rest.Count == 0) return result;

            int mips = Math.Min(arr.mipmapCount, rest.Min(i => i.Tex.mipmapCount));
            int mip = 0;
            while (mip + 1 < mips && (arr.width >> (mip + 1)) >= 32 && (arr.height >> (mip + 1)) >= 32) mip++;
            int tw = Math.Max(1, arr.width >> mip), th = Math.Max(1, arr.height >> mip);

            var sliceThumbs = new float[arr.depth][];
            for (int s = 0; s < arr.depth; s++) sliceThumbs[s] = Thumb(arr, s, mip, tw, th, arr.format);

            var scores = new List<(PackTex it, int slice, float score)>();
            foreach (var it in rest)
            {
                var t = Thumb(it.Tex, 0, mip, tw, th, it.Tex.format);
                var ranked = Enumerable.Range(0, arr.depth)
                    .Select(s => (it, s, Similarity(t, sliceThumbs[s])))
                    .OrderByDescending(x => x.Item3).ToList();
                scores.AddRange(ranked);
                Log.LogInfo($"{it.Name}: beste Ebenen " + string.Join(", ", ranked.Take(3).Select(x => $"{x.s} ({x.Item3:0.00})")));
            }
            foreach (var (it, slice, score) in scores.OrderByDescending(x => x.score))
            {
                if (result.ContainsKey(it) || taken.Contains(slice)) continue;
                if (score < minScore.Value)
                {
                    Log.LogWarning($"{it.Name}: keine Ebene ähnlich genug (bestes freies {slice} = {score:0.00}), übersprungen. Notfalls FesteZuordnung setzen.");
                    result[it] = -1;
                    continue;
                }
                result[it] = slice;
                taken.Add(slice);
            }
            foreach (var k in result.Where(kv => kv.Value < 0).Select(kv => kv.Key).ToList()) result.Remove(k);
            return result;
        }

        private Dictionary<string, int> ParseOverrides()
        {
            var d = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var part in (overrides.Value ?? "").Split(';', ','))
            {
                var kv = part.Split('=');
                if (kv.Length == 2 && int.TryParse(kv[1].Trim(), out int v)) d[kv[0].Trim()] = v;
            }
            return d;
        }

        // Welche Materialien welche Ebene benutzen: nur fürs Log, hilft beim Nachprüfen.
        private void LogSliceMaterials(Texture2DArray arr)
        {
            var bySlice = new Dictionary<int, List<string>>();
            foreach (var m in Resources.FindObjectsOfTypeAll<Material>())
            {
                if (m == null || !m.HasProperty("_BaseMap_Atlas") || m.GetTexture("_BaseMap_Atlas") != arr) continue;
                int s = m.HasProperty("_BaseMap_AtlasSlice") ? Mathf.RoundToInt(m.GetFloat("_BaseMap_AtlasSlice")) : -1;
                if (!bySlice.TryGetValue(s, out var l)) bySlice[s] = l = new List<string>();
                if (l.Count < 4 && !l.Contains(m.name)) l.Add(m.name);
            }
            Log.LogInfo($"{arr.name}: {arr.depth} Ebenen, {arr.format}, {arr.mipmapCount} Mips");
            foreach (var kv in bySlice.OrderBy(k => k.Key))
                Log.LogInfo($"  Ebene {kv.Key}: {string.Join(", ", kv.Value)}");
        }

        private int ApplySingle(PackTex it)
        {
            int n = 0;
            // 1) Passt die Spieltextur genau (Größe + Format): direkt hineinkopieren, dann wirkt es überall.
            foreach (var t in Resources.FindObjectsOfTypeAll<Texture2D>())
            {
                if (t == null || t == it.Tex || !t.name.Equals(it.Name, StringComparison.OrdinalIgnoreCase)) continue;
                if (doneTargets.Contains(t.GetInstanceID())) continue;
                if (t.width != it.Tex.width || t.height != it.Tex.height || Dds.BlockBytes(t.format) != Dds.BlockBytes(it.Tex.format)) continue;
                doneTargets.Add(t.GetInstanceID());
                var backup = new Texture2D(t.width, t.height, t.format, t.mipmapCount, false);
                backup.Apply(false, false);
                for (int m = 0; m < t.mipmapCount; m++) Graphics.CopyTexture(t, 0, m, backup, 0, m);
                var p = new Patch { Target = t, Element = 0, Backup = backup, Src = it };
                patches.Add(p);
                Write(p);
                n++;
            }
            // 2) Sonst in den Materialien austauschen.
            foreach (var m in Resources.FindObjectsOfTypeAll<Material>())
            {
                if (m == null) continue;
                foreach (var prop in m.GetTexturePropertyNames())
                {
                    var cur = m.GetTexture(prop);
                    if (cur == null || cur == it.Tex || !cur.name.Equals(it.Name, StringComparison.OrdinalIgnoreCase)) continue;
                    if (doneTargets.Contains(cur.GetInstanceID())) continue; // schon direkt überschrieben
                    if (!swapped.ContainsKey((m, prop))) swapped[(m, prop)] = cur;
                    m.SetTexture(prop, it.Tex);
                    n++;
                }
            }
            return n;
        }

        private static void Write(Patch p)
        {
            int mips = Math.Min(p.Src.Tex.mipmapCount, p.Target.mipmapCount);
            for (int m = 0; m < mips; m++) Graphics.CopyTexture(p.Src.Tex, 0, m, p.Target, p.Element, m);
        }

        private void RestoreAll()
        {
            foreach (var p in patches)
            {
                if (p.Target != null && p.Backup != null)
                    for (int m = 0; m < p.Backup.mipmapCount; m++) Graphics.CopyTexture(p.Backup, 0, m, p.Target, p.Element, m);
                if (p.Backup != null) Destroy(p.Backup);
            }
            patches.Clear();
            foreach (var kv in swapped) if (kv.Key.Item1 != null) kv.Key.Item1.SetTexture(kv.Key.Item2, kv.Value);
            swapped.Clear();
            doneTargets.Clear();
        }

        // ---------------------------------------------------------------- Bildvergleich

        // Kleines Vorschaubild einer Mip-Stufe als Farbwerte, über die GPU (Spieltexturen sind nicht lesbar).
        private static float[] Thumb(Texture src, int element, int mip, int w, int h, TextureFormat fmt)
        {
            var tmp = new Texture2D(w, h, fmt, false, false);
            tmp.Apply(false, false);
            Graphics.CopyTexture(src, element, mip, tmp, 0, 0);
            var rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            var prev = RenderTexture.active;
            Graphics.Blit(tmp, rt);
            RenderTexture.active = rt;
            var read = new Texture2D(w, h, TextureFormat.RGBA32, false, true);
            read.ReadPixels(new Rect(0, 0, w, h), 0, 0);
            read.Apply();
            RenderTexture.active = prev;
            RenderTexture.ReleaseTemporary(rt);
            var px = read.GetPixels32();
            Destroy(read);
            Destroy(tmp);
            var f = new float[px.Length * 3];
            for (int i = 0; i < px.Length; i++) { f[i * 3] = px[i].r; f[i * 3 + 1] = px[i].g; f[i * 3 + 2] = px[i].b; }
            return f;
        }

        // Mittelwert der Korrelation pro Farbkanal: gleiche Anordnung zählt, andere Farbtöne stören kaum.
        private static float Similarity(float[] a, float[] b)
        {
            float sum = 0;
            for (int c = 0; c < 3; c++)
            {
                double ma = 0, mb = 0; int n = 0;
                for (int i = c; i < a.Length; i += 3) { ma += a[i]; mb += b[i]; n++; }
                ma /= n; mb /= n;
                double cov = 0, va = 0, vb = 0;
                for (int i = c; i < a.Length; i += 3)
                {
                    double da = a[i] - ma, db = b[i] - mb;
                    cov += da * db; va += da * da; vb += db * db;
                }
                sum += (va < 1e-6 || vb < 1e-6) ? 0f : (float)(cov / Math.Sqrt(va * vb));
            }
            return sum / 3f;
        }
    }

    internal static class Dds
    {
        public static int BlockBytes(TextureFormat f)
        {
            switch (f)
            {
                case TextureFormat.DXT1: case TextureFormat.BC4: return 8;
                case TextureFormat.DXT5: case TextureFormat.BC5: case TextureFormat.BC6H: case TextureFormat.BC7: return 16;
                default: return 0;
            }
        }

        public static Texture2D Load(byte[] d, string name)
        {
            if (d.Length < 128 || d[0] != 'D' || d[1] != 'D' || d[2] != 'S' || d[3] != ' ') return null;
            int height = BitConverter.ToInt32(d, 12);
            int width = BitConverter.ToInt32(d, 16);
            int mips = Math.Max(1, BitConverter.ToInt32(d, 28));
            string fourcc = System.Text.Encoding.ASCII.GetString(d, 84, 4);
            int offset = 128;
            TextureFormat fmt;
            bool linear = false;
            if (fourcc == "DX10")
            {
                int dxgi = BitConverter.ToInt32(d, 128);
                offset = 148;
                switch (dxgi)
                {
                    case 98: fmt = TextureFormat.BC7; break;
                    case 99: fmt = TextureFormat.BC7; break;
                    case 71: fmt = TextureFormat.DXT1; break;
                    case 72: fmt = TextureFormat.DXT1; break;
                    case 77: fmt = TextureFormat.DXT5; break;
                    case 78: fmt = TextureFormat.DXT5; break;
                    case 80: fmt = TextureFormat.BC4; linear = true; break;
                    case 83: fmt = TextureFormat.BC5; linear = true; break;
                    default: return null;
                }
            }
            else if (fourcc == "DXT1") fmt = TextureFormat.DXT1;
            else if (fourcc == "DXT5") fmt = TextureFormat.DXT5;
            else return null;

            int bb = BlockBytes(fmt);
            // So viele Mips nehmen, wie wirklich in der Datei stecken.
            long size = 0;
            int have = 0;
            for (int m = 0; m < mips; m++)
            {
                long s = Level(width, height, m, bb);
                if (offset + size + s > d.Length) break;
                size += s;
                have++;
            }
            if (have == 0) return null;
            // Farbtexturen als sRGB wie im Spiel; für die Array-Kopie zählen ohnehin nur die Blöcke.
            var tex = new Texture2D(width, height, fmt, have, linear) { name = name };
            var raw = new byte[size];
            Buffer.BlockCopy(d, offset, raw, 0, (int)size);
            tex.LoadRawTextureData(raw);
            tex.Apply(false, true);
            UnityEngine.Object.DontDestroyOnLoad(tex);
            return tex;
        }

        private static long Level(int w, int h, int mip, int bb)
        {
            int mw = Math.Max(1, w >> mip), mh = Math.Max(1, h >> mip);
            return (long)((mw + 3) / 4) * ((mh + 3) / 4) * bb;
        }
    }
}

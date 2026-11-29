// SfxBaker - decodes built-in AudioClips through Unity's own audio pipeline.
//
// Why this exists:
//   AudioClip.GetData only works for clips Unity imported as DecompressOnLoad / uncompressed.
//   Rhythm Doctor's built-in one-shots (hitsounds, counting voices, metronome, ...) are stored as
//   MP3 inside resources.assets.resS and imported CompressedInMemory, so GetData returns false and
//   those sounds were silently missing from the rendered mix.
//
//   The reliable way to obtain their samples is to let Unity decode them the same way it does at
//   runtime: attach an AudioSource, play the clip, and tap OnAudioFilterRead. That callback runs on
//   the audio thread and receives the *decoded* float samples after Unity has resampled/decompressed
//   the clip. We copy them into a buffer and write a 16-bit WAV.
//
// Constraints:
//   * OnAudioFilterRead is on the audio thread - no Unity API calls, no allocations in the hot loop.
//   * Playback happens in REAL time, so this must run BEFORE the synthetic render clock is armed and
//     before AudioListener is muted. StartRender() calls BakeAll() at the very top.
//   * WAVs are cached on disk next to the render folder chain (DetRender/sfxcache), keyed by clip
//     name + instance-independent identity, so later renders skip the real-time decode entirely.
//   * Nothing here may throw into the game; every step is guarded.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace RDDetRender
{
    /// <summary>
    /// Audio-source tap. One instance per clip being baked; OnAudioFilterRead copies the decoded
    /// float samples into a preallocated buffer. The audio thread only ever writes and flips a flag.
    /// </summary>
    internal sealed class SfxBakeTap : MonoBehaviour
    {
        public float[] buffer;
        public int channels;
        public int rate;
        public int written;
        public volatile bool complete;

        private void OnAudioFilterRead(float[] data, int ch)
        {
            if (complete || buffer == null) return;
            if (channels == 0)
            {
                channels = ch;
                rate = AudioSettings.outputSampleRate > 0 ? AudioSettings.outputSampleRate : 48000;
            }
            if (ch != channels) return;
            int room = buffer.Length - written;
            int n = data.Length < room ? data.Length : room;
            if (n <= 0) { complete = true; return; }
            Array.Copy(data, 0, buffer, written, n);
            written += n;
            // Two extra blocks of tail so truncated/looping clips still flush their last samples.
            if (written >= buffer.Length) complete = true;
        }
    }

    internal static class SfxBaker
    {
        private static string s_cacheDir;
        private static bool s_prepared;
        private static int s_baked;
        private static int s_fromCache;
        private static int s_failed;
        private static readonly List<string> s_failedNames = new List<string>();

        public static int Baked { get { return s_baked; } }
        public static int FromCache { get { return s_fromCache; } }
        public static int Failed { get { return s_failed; } }

        /// <summary>Cache directory is stable across renders; keyed by sound name.</summary>
        public static void Prepare(string cacheDir)
        {
            s_cacheDir = cacheDir;
            s_prepared = false;
            s_baked = 0;
            s_fromCache = 0;
            s_failed = 0;
            s_failedNames.Clear();
            try { if (!string.IsNullOrEmpty(cacheDir)) Directory.CreateDirectory(cacheDir); }
            catch (Exception e) { Debug.LogWarning("[RDDetRender] sfx cache dir: " + e.Message); }
        }

        private static string CacheFile(string name)
        {
            if (string.IsNullOrEmpty(s_cacheDir) || string.IsNullOrEmpty(name)) return null;
            StringBuilder sb = new StringBuilder(name.Length);
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                sb.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_');
            }
            string key = sb.ToString();
            if (key.Length > 64) key = key.Substring(0, 64);
            if (key.Length == 0) key = "clip";
            return Path.Combine(s_cacheDir, key + ".wav");
        }

        /// <summary>True when a previously baked WAV exists for this sound name.</summary>
        public static string Cached(string name)
        {
            string file = CacheFile(name);
            if (file == null || !File.Exists(file)) return null;
            return new FileInfo(file).Length > 44 ? file : null;
        }

        /// <summary>
        /// Bakes every short built-in clip through a real AudioSource. Blocks the calling thread
        /// while the clips play (bounded by BakeTimeoutMs) - intended for StartRender(), before the
        /// synthetic clock and mute are installed.
        /// </summary>
        public static void BakeAll(float timeoutMs)
        {
            if (s_prepared) return;
            s_prepared = true;

            List<KeyValuePair<string, AudioClip>> clips = CollectClips();
            if (clips.Count == 0) return;

            string dir = s_cacheDir;
            if (string.IsNullOrEmpty(dir))
            {
                Debug.LogWarning("[RDDetRender] sfx bake skipped: no cache dir");
                return;
            }

            int rate = AudioSettings.outputSampleRate > 0 ? AudioSettings.outputSampleRate : 48000;
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);

            for (int i = 0; i < clips.Count; i++)
            {
                if (DateTime.UtcNow > deadline) { s_failed += clips.Count - i; break; }
                string name = clips[i].Key;
                AudioClip clip = clips[i].Value;
                string file = CacheFile(name);
                if (file == null || clip == null) continue;
                if (File.Exists(file) && new FileInfo(file).Length > 44) { s_fromCache++; continue; }

                if (!BakeOne(clip, file, rate))
                {
                    s_failed++;
                    if (s_failedNames.Count < 40) s_failedNames.Add(string.IsNullOrEmpty(name) ? "<unnamed>" : name);
                }
                else s_baked++;
            }
        }

        public static string Report()
        {
            if (s_baked == 0 && s_fromCache == 0 && s_failed == 0) return string.Empty;
            return "sfx bake: " + s_baked + " decoded, " + s_fromCache + " cached, " + s_failed + " failed" +
                   (s_failedNames.Count > 0 ? " [" + string.Join(", ", s_failedNames.ToArray()) + "]" : string.Empty);
        }

        /// <summary>Enumerate AudioManager.audioLib plus every loaded short AudioClip.</summary>
        private static List<KeyValuePair<string, AudioClip>> CollectClips()
        {
            Dictionary<string, AudioClip> found = new Dictionary<string, AudioClip>(StringComparer.OrdinalIgnoreCase);
            try
            {
                AudioManager am = UnityEngine.Object.FindObjectOfType<AudioManager>();
                if (am != null)
                {
                    FieldInfo lib = typeof(AudioManager).GetField("audioLib",
                        BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                    if (lib != null)
                    {
                        Dictionary<string, AudioClip> dict = lib.GetValue(am) as Dictionary<string, AudioClip>;
                        if (dict != null)
                        {
                            foreach (KeyValuePair<string, AudioClip> kv in dict)
                                if (kv.Value != null && !found.ContainsKey(kv.Key)) found[kv.Key] = kv.Value;
                        }
                    }
                }
            }
            catch (Exception e) { Debug.LogWarning("[RDDetRender] audioLib enum: " + e.Message); }

            // Also pick up clips that are loaded but not in audioLib (e.g. per-level sounds).
            try
            {
                UnityEngine.Object[] all = Resources.FindObjectsOfTypeAll<AudioClip>();
                for (int i = 0; i < all.Length; i++)
                {
                    AudioClip c = all[i] as AudioClip;
                    if (c == null || string.IsNullOrEmpty(c.name)) continue;
                    if (!found.ContainsKey(c.name)) found[c.name] = c;
                }
            }
            catch (Exception e) { Debug.LogWarning("[RDDetRender] clip enum: " + e.Message); }

            List<KeyValuePair<string, AudioClip>> result = new List<KeyValuePair<string, AudioClip>>();
            foreach (KeyValuePair<string, AudioClip> kv in found)
            {
                AudioClip c = kv.Value;
                if (c == null || c.samples <= 0 || c.frequency <= 0) continue;
                // one-shots only; never expand a song-length clip into a 500 MB wav
                if ((long)c.samples > (long)c.frequency * 30L) continue;
                result.Add(kv);
            }
            return result;
        }

        /// <summary>Play one clip through a temporary AudioSource and capture its decoded PCM.</summary>
        private static bool BakeOne(AudioClip clip, string file, int outputRate)
        {
            GameObject go = null;
            AudioSource src = null;
            SfxBakeTap tap = null;
            try
            {
                // Fast path: uncompressed / DecompressOnLoad clips need no real-time playback at all.
                // Only the MP3 (CompressedInMemory) ones actually need Unity to decode them.
                int directCh = clip.channels;
                if (directCh > 0 && clip.samples > 0)
                {
                    float[] direct = new float[(long)clip.samples * directCh > int.MaxValue
                        ? int.MaxValue : clip.samples * directCh];
                    if (clip.GetData(direct, 0))
                    {
                        WriteWav(file, direct, direct.Length, directCh, clip.frequency);
                        return true;
                    }
                }

                int frames = Mathf.Max(1, clip.samples);
                // Output sample count = clip duration at the device rate, plus a small tail. Unity
                // resamples from clip.frequency to outputRate when feeding OnAudioFilterRead.
                double seconds = (double)frames / clip.frequency;
                int outFrames = Mathf.Max(1, (int)Math.Ceiling(seconds * outputRate)) + 4096;
                int ch = Mathf.Max(1, clip.channels);

                go = new GameObject("__rd_sfx_bake");
                go.hideFlags = HideFlags.HideAndDontSave;
                src = go.AddComponent<AudioSource>();
                src.playOnAwake = false;
                src.clip = clip;
                src.volume = 1f;
                src.pitch = 1f;
                src.panStereo = 0f;
                src.spatialBlend = 0f;
                src.bypassEffects = true;
                src.bypassListenerEffects = true;
                src.bypassReverbZones = true;
                src.loop = false;

                tap = go.AddComponent<SfxBakeTap>();
                tap.buffer = new float[(long)outFrames * ch > int.MaxValue ? int.MaxValue : outFrames * ch];

                src.Play();
                // Real-time wait: audio thread fills the buffer. Give it the clip duration plus a
                // generous floor; OnAudioFilterRead at 48k stereo needs ~0.1 s for a 0.3 s sound.
                double waitMs = Math.Max(600.0, seconds * 1000.0 + 900.0);
                DateTime end = DateTime.UtcNow.AddMilliseconds(waitMs);
                while (!tap.complete && DateTime.UtcNow < end) System.Threading.Thread.Sleep(8);

                src.Stop();
                if (tap.written <= 0)
                {
                    Debug.LogWarning("[RDDetRender] sfx bake got no samples for '" + clip.name + "'");
                    return false;
                }

                int written = tap.written < tap.buffer.Length ? tap.written : tap.buffer.Length;
                int outCh = tap.channels > 0 ? tap.channels : ch;
                int outRate = tap.rate > 0 ? tap.rate : outputRate;
                WriteWav(file, tap.buffer, written, outCh, outRate);
                return true;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[RDDetRender] sfx bake '" + (clip != null ? clip.name : "?") + "': " + e.Message);
                return false;
            }
            finally
            {
                try { if (src != null) src.Stop(); } catch { }
                if (go != null)
                {
                    if (Application.isPlaying) UnityEngine.Object.Destroy(go);
                    else UnityEngine.Object.DestroyImmediate(go);
                }
            }
        }

        /// <summary>16-bit PCM wav, same layout as SfxBank.WriteWav (kept separate to avoid coupling).</summary>
        private static void WriteWav(string path, float[] data, int count, int channels, int rate)
        {
            int frames = count / channels;
            if (frames <= 0) throw new IOException("no complete frames");
            int dataCount = frames * channels;
            int dataBytes = dataCount * 2;
            using (FileStream fs = new FileStream(path, FileMode.Create, FileAccess.Write))
            using (BinaryWriter w = new BinaryWriter(fs))
            {
                w.Write(new char[] { 'R', 'I', 'F', 'F' });
                w.Write(36 + dataBytes);
                w.Write(new char[] { 'W', 'A', 'V', 'E' });
                w.Write(new char[] { 'f', 'm', 't', ' ' });
                w.Write(16);
                w.Write((short)1);
                w.Write((short)channels);
                w.Write(rate);
                w.Write(rate * channels * 2);
                w.Write((short)(channels * 2));
                w.Write((short)16);
                w.Write(new char[] { 'd', 'a', 't', 'a' });
                w.Write(dataBytes);
                for (int i = 0; i < dataCount; i++)
                {
                    float v = data[i];
                    if (v > 1f) v = 1f; else if (v < -1f) v = -1f;
                    w.Write((short)Math.Round(v * 32767f));
                }
            }
        }
    }
}

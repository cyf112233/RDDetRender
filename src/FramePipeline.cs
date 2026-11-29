// RDDetRender - frame sink that keeps Unity's main thread out of the encoder's way.
//
// What it used to do: read the preview RenderTexture back, re-upload it with Apply(), deflate it
// into a PNG and write that file - all inside the capture coroutine. At 4224x2376 one frame is
// 30 MB of pixels, and fast zlib on this machine manages ~117 MB/s, so a single EncodeToPNG()
// costs ~0.3 s. Add the readback, the needless GPU re-upload and the 14 GB of intermediate PNGs
// that ffmpeg then has to decode again (28 ms per 4K frame), and 2 fps was the honest result.
//
// What it does now: the capture loop copies the readback into a pooled buffer and hands it over;
// two worker modes consume it.
//   * pipe - raw RGBA straight into ffmpeg's stdin. No PNG, no intermediate files, no second
//            pass, and libx264 runs on its own threads while the next frame is being rendered.
//            RGBA32 is the texture format D3D can copy straight out of the render target; asking
//            ReadPixels for RGB24 makes the driver run a per-pixel repack shader, which on this
//            machine's software rasteriser was costing more than the render itself.
//   * png  - fallback when ffmpeg is missing: our own PNG encoder (filter=None + fastest deflate)
//            spread over all cores.
// The buffer pool doubles as the backpressure mechanism: when every slot is busy the capture loop
// blocks instead of growing an unbounded queue in RAM.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using UnityEngine;

namespace RDDetRender
{
    internal struct FrameJob
    {
        public byte[] Buffer;
        public int Index;
    }

    internal sealed class FramePipeline
    {
        public const int Slots = 4;          // 4 x 30 MB at 4K - enough to hide the encoder latency

        private readonly int _width;
        private readonly int _height;
        private readonly int _channels;      // 4 = RGBA32 readback, 3 = RGB24 fallback
        private readonly string _folder;
        private readonly bool _piped;
        private readonly BlockingCollection<byte[]> _free;
        private readonly BlockingCollection<FrameJob> _jobs;
        private readonly List<Thread> _threads = new List<Thread>();
        private readonly StringBuilder _encoderLog = new StringBuilder();
        private readonly object _logLock = new object();

        private Process _encoder;
        private Stream _pipe;
        private volatile bool _closing;
        private volatile string _error;
        private int _written;
        private long _startedTicks;

        private FramePipeline(string folder, int width, int height, int channels, bool piped, int slots)
        {
            _folder = folder;
            _width = width;
            _height = height;
            _channels = channels;
            _piped = piped;
            _free = new BlockingCollection<byte[]>(slots);
            _jobs = new BlockingCollection<FrameJob>(slots);
            int size = width * height * channels;
            for (int i = 0; i < slots; i++) _free.Add(new byte[size]);
        }

        public bool Piped { get { return _piped; } }
        public bool Failed { get { return _error != null; } }
        public string Error { get { return _error; } }
        public int Written { get { return _written; } }

        // ------------------------------------------------------------------ factories
        public static FramePipeline ForPipe(int width, int height, int channels)
        {
            FramePipeline p = new FramePipeline(null, width, height, channels, true, Slots);
            p.Spawn(p.PipeWorker, "DetRender encoder pipe");
            return p;
        }

        /// <summary>PNG-sequence sink. Unused since MP4 became mandatory (kept as a debug fallback).</summary>
        public static FramePipeline ForPng(string folder, int width, int height, int channels, int workers)
        {
            int n = Mathf.Clamp(workers, 1, 8);
            FramePipeline p = new FramePipeline(folder, width, height, channels, false, Mathf.Clamp(n, 2, Slots + 2));
            for (int i = 0; i < n; i++) p.Spawn(p.PngWorker, "DetRender png " + i);
            return p;
        }

        private void Spawn(ThreadStart body, string name)
        {
            Thread t = new Thread(body);
            t.IsBackground = true;
            t.Name = name;
            t.Priority = System.Threading.ThreadPriority.BelowNormal;   // never steal a core from the render loop
            t.Start();
            _threads.Add(t);
        }

        // ------------------------------------------------------------------ encoder
        /// <summary>
        /// Starts ffmpeg and wires its stdin to the pipe worker. Called once, from the capture loop,
        /// after frame 0 has told us where the soundtrack sits inside the song file.
        /// </summary>
        public string StartEncoder(string exe, string args, string folder)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(exe, args);
                psi.WorkingDirectory = folder;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardInput = true;
                psi.RedirectStandardError = true;    // must be drained, or ffmpeg blocks on a full pipe
                _encoder = Process.Start(psi);
                _encoder.ErrorDataReceived += OnEncoderOutput;
                _encoder.BeginErrorReadLine();
                _pipe = _encoder.StandardInput.BaseStream;
                _startedTicks = Stopwatch.GetTimestamp();
                return null;
            }
            catch (Exception e)
            {
                _error = e.GetType().Name + ": " + e.Message;
                return _error;
            }
        }

        private void OnEncoderOutput(object sender, DataReceivedEventArgs e)
        {
            if (e.Data == null) return;
            lock (_logLock)
            {
                _encoderLog.AppendLine(e.Data);
                if (_encoderLog.Length > 4000) _encoderLog.Remove(0, _encoderLog.Length - 4000);
            }
        }

        public string EncoderTail()
        {
            lock (_logLock) { return _encoderLog.ToString().Trim(); }
        }

        // ------------------------------------------------------------------ producer side
        /// <summary>Blocks until a buffer is free. Returns null when the pipeline is shutting down.</summary>
        public byte[] Rent()
        {
            while (true)
            {
                byte[] buf;
                if (_free.TryTake(out buf, 50)) return buf;
                if (_closing || _error != null) return null;
            }
        }

        /// <summary>Hands a filled buffer to the workers. Returns false when the frame was dropped.</summary>
        public bool Submit(byte[] buffer, int index)
        {
            if (buffer == null) return false;
            if (_closing || _error != null)
            {
                Return(buffer);
                return false;
            }
            try
            {
                _jobs.Add(new FrameJob { Buffer = buffer, Index = index });
                return true;
            }
            catch (InvalidOperationException)
            {
                Return(buffer);
                return false;
            }
        }

        private void Return(byte[] buffer)
        {
            if (buffer == null) return;
            try { _free.TryAdd(buffer); } catch (ObjectDisposedException) { }
        }

        // ------------------------------------------------------------------ worker side
        private void PngWorker()
        {
            foreach (FrameJob job in _jobs.GetConsumingEnumerable())
            {
                try
                {
                    string path = Path.Combine(_folder, "frame_" +
                        job.Index.ToString("D5", CultureInfo.InvariantCulture) + ".png");
                    FastPng.Write(path, job.Buffer, _width, _height, _channels);
                    Interlocked.Increment(ref _written);
                }
                catch (Exception e) { _error = "png write failed: " + e.Message; }
                finally { Return(job.Buffer); }
            }
        }

        private void PipeWorker()
        {
            foreach (FrameJob job in _jobs.GetConsumingEnumerable())
            {
                try
                {
                    Stream s = _pipe;
                    if (s == null) throw new IOException("encoder not started");
                    s.Write(job.Buffer, 0, job.Buffer.Length);
                    Interlocked.Increment(ref _written);
                }
                catch (Exception e) { _error = "encoder pipe closed: " + e.Message; }
                finally { Return(job.Buffer); }
            }
        }

        // ------------------------------------------------------------------ shutdown
        /// <summary>
        /// Stops accepting frames and finalises on a background thread: the capture loop must return
        /// to Unity immediately, while joining the workers and waiting for ffmpeg's muxer to write
        /// the moov atom can take seconds.
        /// </summary>
        public void Close(string label, Action<string> log) { Close(label, log, null); }

        /// <summary>
        /// Same as Close(), but onFinalized runs on the finalise thread once the encoder has exited
        /// and out.mp4 is complete. Used to mix the level's PlaySound events into the finished file:
        /// the event list is only known after the last frame, so it cannot be part of the encoder's
        /// filter graph that was fixed at frame 0.
        /// </summary>
        public void Close(string label, Action<string> log, Action<string> onFinalized)
        {
            if (_closing) return;
            _closing = true;
            try { _jobs.CompleteAdding(); } catch (ObjectDisposedException) { }

            Thread t = new Thread(delegate ()
            {
                for (int i = 0; i < _threads.Count; i++)
                {
                    try { if (!_threads[i].Join(120000)) _error = "worker timeout"; }
                    catch { }
                }

                if (_piped)
                {
                    Stream s = _pipe;
                    if (s != null)
                    {
                        try { s.Flush(); s.Close(); } catch { }
                    }
                    if (_encoder != null)
                    {
                        if (!_encoder.WaitForExit(900000))
                        {
                            try { _encoder.Kill(); } catch { }
                            // Killing the encoder leaves an un-finalised MP4: mdat is there but
                            // the moov atom never gets written, so no player can open it.
                            _error = "ffmpeg timed out (out.mp4 has no moov atom, not playable)";
                        }
                        int code = -1;
                        try { code = _encoder.ExitCode; } catch { }
                        double secs = (Stopwatch.GetTimestamp() - _startedTicks) / (double)Stopwatch.Frequency;
                        if (code == 0)
                            log(label + " closed: mp4 ready (" + _written + " frames, " +
                                secs.ToString("0.0", CultureInfo.InvariantCulture) + "s of encoder time)");
                        else
                        {
                            log(label + " ffmpeg exit code " + code + " " + EncoderTail());
                            if (_error == null) _error = "ffmpeg exit code " + code;
                        }
                    }
                }
                log(label + " flushed: " + _written + " frames" + (_error == null ? "" : " (" + _error + ")"));

                if (onFinalized != null)
                {
                    try { onFinalized(_error); }
                    catch (Exception e) { log(label + " post-process failed: " + e.Message); }
                }
            });
            t.IsBackground = true;
            t.Name = "DetRender finalize";
            t.Start();
        }
    }

    /// <summary>
    /// Minimal PNG writer for the no-ffmpeg path. Filter type 0 on every row and deflate at the
    /// fastest level, because the point is throughput, not the last 20% of file size.
    /// </summary>
    internal static class FastPng
    {
        private static readonly byte[] Signature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        private static readonly uint[] CrcTable = BuildCrcTable();

        public static void Write(string path, byte[] px, int width, int height, int channels)
        {
            int stride = width * channels;
            using (FileStream fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            {
                fs.Write(Signature, 0, Signature.Length);

                byte[] ihdr = new byte[13];
                PutUInt(ihdr, 0, (uint)width);
                PutUInt(ihdr, 4, (uint)height);
                ihdr[8] = 8;                          // bit depth
                ihdr[9] = (byte)(channels == 4 ? 6 : 2);   // 6 = truecolour+alpha, 2 = truecolour
                Chunk(fs, 0x49484452, ihdr, 13);   // IHDR

                byte[] idat = Compress(px, width, height, stride);
                Chunk(fs, 0x49444154, idat, idat.Length);   // IDAT
                Chunk(fs, 0x49454E44, null, 0);             // IEND
            }
        }

        private static byte[] Compress(byte[] rgb, int width, int height, int stride)
        {
            using (MemoryStream ms = new MemoryStream(stride * height / 4 + 1024))
            {
                ms.WriteByte(0x78);   // zlib: deflate, 32K window
                ms.WriteByte(0x01);   // fastest

                ulong s1 = 1, s2 = 0;
                byte[] row = new byte[stride + 1];
                using (DeflateStream ds = new DeflateStream(ms, System.IO.Compression.CompressionLevel.Fastest, true))
                {
                    // Unity keeps textures bottom-up, PNG wants top-down.
                    for (int y = 0; y < height; y++)
                    {
                        row[0] = 0;
                        Buffer.BlockCopy(rgb, (height - 1 - y) * stride, row, 1, stride);
                        ds.Write(row, 0, row.Length);
                        for (int i = 0; i < row.Length; i++)
                        {
                            s1 += row[i];
                            s2 += s1;
                        }
                        s1 %= 65521;
                        s2 %= 65521;
                    }
                }

                uint adler = (uint)((s2 << 16) | s1);
                ms.WriteByte((byte)(adler >> 24));
                ms.WriteByte((byte)(adler >> 16));
                ms.WriteByte((byte)(adler >> 8));
                ms.WriteByte((byte)adler);
                return ms.ToArray();
            }
        }

        private static void Chunk(Stream s, uint type, byte[] data, int length)
        {
            byte[] head = new byte[8];
            PutUInt(head, 0, (uint)length);
            PutUInt(head, 4, type);
            s.Write(head, 0, 8);
            if (length > 0) s.Write(data, 0, length);

            uint crc = 0xFFFFFFFF;
            crc = Crc(crc, head, 4, 4);
            if (length > 0) crc = Crc(crc, data, 0, length);
            crc ^= 0xFFFFFFFF;

            byte[] tail = new byte[4];
            PutUInt(tail, 0, crc);
            s.Write(tail, 0, 4);
        }

        private static uint Crc(uint crc, byte[] data, int offset, int count)
        {
            for (int i = 0; i < count; i++) crc = CrcTable[(crc ^ data[offset + i]) & 0xFF] ^ (crc >> 8);
            return crc;
        }

        private static uint[] BuildCrcTable()
        {
            uint[] table = new uint[256];
            for (uint n = 0; n < 256; n++)
            {
                uint c = n;
                for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                table[n] = c;
            }
            return table;
        }

        private static void PutUInt(byte[] target, int offset, uint value)
        {
            target[offset] = (byte)(value >> 24);
            target[offset + 1] = (byte)(value >> 16);
            target[offset + 2] = (byte)(value >> 8);
            target[offset + 3] = (byte)value;
        }
    }
}

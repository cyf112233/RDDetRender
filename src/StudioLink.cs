// Binary bridge between the off-screen Compose renderer and its host.
//
// The studio process rasterises the real Miuix tree into RGBA pixels; this class accepts those
// frames on a private TCP pair and hands them to StudioView, which blits them inside the game's own
// frame. Input travels back the other way as short text commands. Two one-way streams instead of
// one duplex stream keep the framing trivial: a frame is pure binary, an event is a line of text.
//
// The game remains the only window and the only focus target. There is no SetParent, no AWT window
// to hide, and no WM_MOUSEWHEEL forwarding - IMGUI already sees every event.

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using UnityEngine;

namespace RDDetRender
{
    internal static class StudioLink
    {
        private const uint FrameMagic = 0x31464452;  // "RDF1", little endian
        private const int HeaderSize = 16;           // magic, w, h, seq
        private const int MaxDimension = 4096;

        private static TcpListener _frameServer;
        private static TcpListener _eventServer;
        private static Thread _frameThread;
        private static Thread _eventThread;
        private static volatile bool _run;
        private static int _port;

        private static readonly object _frameLock = new object();
        private static byte[] _pixels;
        private static int _w, _h, _seq;
        private static long _frameBytes;
        private static int _frames;

        private static readonly BlockingCollection<string> _events = new BlockingCollection<string>();
        private static TcpClient _eventClient;
        private static NetworkStream _eventStream;

        public static int Width { get { lock (_frameLock) return _w; } }
        public static int Height { get { lock (_frameLock) return _h; } }
        public static int Sequence { get { lock (_frameLock) return _seq; } }
        public static int Frames { get { return _frames; } }
        public static long Bytes { get { return _frameBytes; } }
        public static bool Connected { get { return _run && _eventClient != null && _eventClient.Connected; } }

        public static void Start(int port)
        {
            if (_run) return;
            _port = port;
            _run = true;
            try
            {
                _frameServer = new TcpListener(IPAddress.Loopback, port + 1);
                _frameServer.Start(8);
                _frameThread = new Thread(FrameLoop);
                _frameThread.IsBackground = true;
                _frameThread.Name = "DetRender frame in";
                _frameThread.Start();

                _eventServer = new TcpListener(IPAddress.Loopback, port + 2);
                _eventServer.Start(8);
                _eventThread = new Thread(EventLoop);
                _eventThread.IsBackground = true;
                _eventThread.Name = "DetRender events out";
                _eventThread.Start();
                Debug.Log("[RDDetRender] studio link listening on " + (port + 1) + "/" + (port + 2));
            }
            catch (Exception e)
            {
                Debug.LogError("[RDDetRender] studio link failed: " + e.Message);
                Stop();
            }
        }

        public static void Stop()
        {
            _run = false;
            try { if (_frameServer != null) _frameServer.Stop(); } catch (Exception) { }
            try { if (_eventServer != null) _eventServer.Stop(); } catch (Exception) { }
            try { if (_eventClient != null) _eventClient.Close(); } catch (Exception) { }
            _eventClient = null;
            _eventStream = null;
            lock (_frameLock) { _pixels = null; _w = _h = _seq = 0; }
        }

        /// <summary>Latest complete frame; the caller uploads it on the Unity main thread.</summary>
        public static bool TakeFrame(out byte[] pixels, out int w, out int h, out int seq)
        {
            lock (_frameLock)
            {
                pixels = _pixels;
                w = _w;
                h = _h;
                seq = _seq;
                return pixels != null && w > 0 && h > 0;
            }
        }

        /// <summary>Queue an input command for the studio process (fire and forget).</summary>
        public static void Send(string command)
        {
            if (!_run || command == null) return;
            if (_events.Count > 256) return;   // a stuck consumer must not grow without bound
            try { _events.Add(command); } catch (Exception) { }
        }

        private static void FrameLoop()
        {
            byte[] head = new byte[HeaderSize];
            while (_run)
            {
                try
                {
                    using (TcpClient client = _frameServer.AcceptTcpClient())
                    {
                        client.NoDelay = true;
                        using (NetworkStream s = client.GetStream())
                        {
                            while (_run)
                            {
                                if (!ReadExact(s, head, HeaderSize)) break;
                                if (ReadU32(head, 0) != FrameMagic) break;
                                int w = ReadI32(head, 4);
                                int h = ReadI32(head, 8);
                                int seq = ReadI32(head, 12);
                                if (w <= 0 || h <= 0 || w > MaxDimension || h > MaxDimension) break;

                                int len = w * h * 4;   // studio sends unpremultiplied RGBA8888
                                byte[] buf = new byte[len];
                                if (!ReadExact(s, buf, len)) break;
                                lock (_frameLock)
                                {
                                    _pixels = buf;
                                    _w = w;
                                    _h = h;
                                    _seq = seq;
                                }
                                _frames++;
                                _frameBytes += len;
                            }
                        }
                    }
                }
                catch (Exception e)
                {
                    if (_run) Debug.Log("[RDDetRender] studio frame link: " + e.Message);
                    Thread.Sleep(200);
                }
            }
        }

        private static void EventLoop()
        {
            byte[] hello = new byte[4];
            while (_run)
            {
                try
                {
                    _eventClient = _eventServer.AcceptTcpClient();
                    _eventClient.NoDelay = true;
                    _eventStream = _eventClient.GetStream();
                    // studio opens with a 4-byte magic so a half-open connection is obvious
                    if (!ReadExact(_eventStream, hello, 4)) throw new IOException("event hello");
                    string line;
                    while (_run && _events.TryTake(out line, 250))
                    {
                        byte[] b = Encoding.ASCII.GetBytes(line + "\n");
                        _eventStream.Write(b, 0, b.Length);
                    }
                }
                catch (Exception e)
                {
                    if (_run) Debug.Log("[RDDetRender] studio event link: " + e.Message);
                }
                finally
                {
                    try { if (_eventClient != null) _eventClient.Close(); } catch (Exception) { }
                    _eventClient = null;
                    _eventStream = null;
                }
            }
        }

        private static bool ReadExact(Stream s, byte[] dst, int count)
        {
            int n = 0;
            while (n < count)
            {
                int got = s.Read(dst, n, count - n);
                if (got <= 0) return false;
                n += got;
            }
            return true;
        }

        private static uint ReadU32(byte[] b, int i)
        {
            return (uint)(b[i] | (b[i + 1] << 8) | (b[i + 2] << 16) | (b[i + 3] << 24));
        }

        private static int ReadI32(byte[] b, int i)
        {
            return (int)ReadU32(b, i);
        }
    }
}

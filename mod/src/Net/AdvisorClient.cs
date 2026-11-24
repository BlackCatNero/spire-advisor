using System;
using System.Buffers.Binary;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;

namespace SpireAdvisor.Net;

/// <summary>An inference request for advisor_server.py: JSON header + OBS frame bytes.</summary>
public sealed class Request
{
    public JsonObject Header = new JsonObject();
    public byte[] Frame = Array.Empty<byte>();
    public long Serial;
}

/// <summary>
/// Asynchronous TCP client for advisor_server.py, owned by one background thread so the game's main thread
/// never blocks on network I/O. New requests supersede unsent older ones; dropped or refused connections
/// retry automatically and increment <see cref="ConnectGeneration"/> on every fresh handshake.
/// </summary>
public sealed class AdvisorClient : IDisposable
{
    private readonly string _host;
    private readonly int _port;
    private readonly Thread _thread;
    private readonly object _lock = new object();
    private readonly AutoResetEvent _wake = new AutoResetEvent(false);
    private Request? _pending;
    private JsonObject? _reply;
    private long _replySerial;
    private volatile bool _stop;

    public volatile bool Connected;
    public volatile int ConnectGeneration;
    public volatile string Status = "";
    public JsonObject? Hello { get; private set; }

    public AdvisorClient(string host, int port)
    {
        _host = host;
        _port = port;
        _thread = new Thread(Run) { IsBackground = true, Name = "SpireAdvisor.net" };
        _thread.Start();
    }

    public void Post(Request r)
    {
        lock (_lock)
        {
            _pending = r;
        }
        _wake.Set();
    }

    /// <summary>The newest reply not taken yet, with the serial of its request.</summary>
    public JsonObject? TakeReply(out long serial)
    {
        lock (_lock)
        {
            JsonObject? r = _reply;
            serial = _replySerial;
            _reply = null;
            return r;
        }
    }

    private void Run()
    {
        while (!_stop)
        {
            try
            {
                using TcpClient tcp = new TcpClient { NoDelay = true };
                tcp.Connect(_host, _port);
                using NetworkStream s = tcp.GetStream();
                s.ReadTimeout = 30000;
                JsonObject helloReq = new JsonObject
                {
                    ["op"] = "hello",
                    ["client"] = "SpireAdvisor/" + Entry.Version,
                };
                JsonObject hello = Exchange(s, helloReq, Array.Empty<byte>());
                Hello = hello;
                ConnectGeneration++;
                Connected = true;
                Status = "";
                while (!_stop)
                {
                    Request? r = null;
                    lock (_lock)
                    {
                        if (_pending != null)
                        {
                            r = _pending;
                            _pending = null;
                        }
                    }
                    if (r == null)
                    {
                        _wake.WaitOne(250);
                        continue;
                    }
                    JsonObject reply = Exchange(s, r.Header, r.Frame);
                    lock (_lock)
                    {
                        _reply = reply;
                        _replySerial = r.Serial;
                    }
                }
            }
            catch (Exception e) when (e is IOException or SocketException or JsonException or InvalidDataException or ObjectDisposedException)
            {
                Connected = false;
                Status = e.Message;
                for (int i = 0; i < 30 && !_stop; i++)
                {
                    Thread.Sleep(100);
                }
            }
        }
    }

    private static JsonObject Exchange(NetworkStream s, JsonObject header, byte[] frame)
    {
        byte[] json = Encoding.UTF8.GetBytes(header.ToJsonString());
        byte[] msg = new byte[8 + json.Length + frame.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(msg.AsSpan(0, 4), (uint)(4 + json.Length + frame.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(msg.AsSpan(4, 4), (uint)json.Length);
        json.CopyTo(msg, 8);
        frame.CopyTo(msg, 8 + json.Length);
        s.Write(msg);
        byte[] len = ReadExactly(s, 4);
        int n = (int)BinaryPrimitives.ReadUInt32LittleEndian(len);
        if (n <= 0 || n > 64 << 20)
        {
            throw new InvalidDataException("bad reply length " + n);
        }
        JsonNode? node = JsonNode.Parse(ReadExactly(s, n));
        return node as JsonObject ?? throw new InvalidDataException("reply is not a JSON object");
    }

    private static byte[] ReadExactly(NetworkStream s, int n)
    {
        byte[] b = new byte[n];
        int got = 0;
        while (got < n)
        {
            int k = s.Read(b, got, n - got);
            if (k <= 0)
            {
                throw new IOException("server closed the connection");
            }
            got += k;
        }
        return b;
    }

    public void Dispose()
    {
        _stop = true;
        _wake.Set();
    }
}

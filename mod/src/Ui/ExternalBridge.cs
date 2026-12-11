using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace SpireAdvisor.Ui;

/// <summary>
/// Localhost newline-JSON channel. The mod publishes state and reads commands. The external window is the only UI.
/// </summary>
public sealed class ExternalBridge : IDisposable
{
    private readonly object _gate = new object();
    private readonly ConcurrentQueue<string> _commands = new ConcurrentQueue<string>();
    private readonly ConcurrentDictionary<int, TcpClient> _clients = new ConcurrentDictionary<int, TcpClient>();
    private TcpListener? _listener;
    private Thread? _accept;
    private int _nextId;
    private string _json = "{\"type\":\"state\"}\n";
    private long _version;
    private volatile bool _stop;

    public int Port { get; private set; }

    public void Start(int port)
    {
        Port = port;
        try
        {
            _listener = new TcpListener(IPAddress.Loopback, port);
            _listener.Start();
        }
        catch (Exception e)
        {
            SpireAdvisor.Log.Warn($"external gui port {port} unavailable: {e.Message}");
            _listener = null;
            return;
        }
        _accept = new Thread(AcceptLoop) { IsBackground = true, Name = "SpireAdvisorGui" };
        _accept.Start();
        SpireAdvisor.Log.Info($"external gui listening on 127.0.0.1:{port}");
    }

    public void Publish(string json)
    {
        string line = json.IndexOf('\n') >= 0 ? json.Replace("\r", "").Replace("\n", " ") : json;
        lock (_gate)
        {
            _json = line + "\n";
            _version++;
        }
    }

    public bool TryDequeue(out string line) => _commands.TryDequeue(out line!);

    public void Dispose()
    {
        _stop = true;
        try { _listener?.Stop(); } catch { }
        foreach (TcpClient client in _clients.Values)
        {
            try { client.Close(); } catch { }
        }
        _clients.Clear();
    }

    private void AcceptLoop()
    {
        while (!_stop && _listener != null)
        {
            TcpClient client;
            try
            {
                client = _listener.AcceptTcpClient();
            }
            catch
            {
                if (_stop)
                {
                    return;
                }
                continue;
            }
            client.NoDelay = true;
            int id = Interlocked.Increment(ref _nextId);
            _clients[id] = client;
            Thread worker = new Thread(() => ClientLoop(id, client)) { IsBackground = true, Name = "SpireAdvisorGuiClient" };
            worker.Start();
        }
    }

    private void ClientLoop(int id, TcpClient client)
    {
        try
        {
            using NetworkStream stream = client.GetStream();
            using StreamReader reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
            long seen = -1;
            while (!_stop && client.Connected)
            {
                string? payload = null;
                lock (_gate)
                {
                    if (_version != seen)
                    {
                        payload = _json;
                        seen = _version;
                    }
                }
                if (payload != null)
                {
                    byte[] bytes = Encoding.UTF8.GetBytes(payload);
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush();
                }
                if (stream.DataAvailable)
                {
                    string? line = reader.ReadLine();
                    if (line == null)
                    {
                        break;
                    }
                    if (line.Length > 0)
                    {
                        _commands.Enqueue(line);
                    }
                }
                else
                {
                    Thread.Sleep(40);
                }
            }
        }
        catch
        {
            // Client closed.
        }
        finally
        {
            _clients.TryRemove(id, out _);
            try { client.Close(); } catch { }
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace EasyShell.Tests.Infrastructure
{
    /// <summary>
    /// An HTTP server on the loopback address, for the download and web-API scenarios: tests never reach the internet, and a TcpListener needs neither administrator rights nor a URL reservation, as HttpListener does on Windows. GET serves the registered routes; POST to <c>/echo</c> answers with a JSON object holding the method, the content type and the body it received.
    /// </summary>
    public sealed class LocalWebServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly Dictionary<string, (string ContentType, byte[] Body)> _routes = new(StringComparer.Ordinal);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;

        public LocalWebServer()
        {
            _listener.Start();
            _loop = Task.Run(AcceptLoop);
        }

        public string BaseUrl => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

        public LocalWebServer Serve(string path, string contentType, string body) => Serve(path, contentType, Encoding.UTF8.GetBytes(body));

        public LocalWebServer Serve(string path, string contentType, byte[] body)
        {
            lock (_routes) _routes[path] = (contentType, body);
            return this;
        }

        private async Task AcceptLoop()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
                catch { return; }
                _ = Task.Run(() => Handle(client));
            }
        }

        private void Handle(TcpClient client)
        {
            using (client)
            using (NetworkStream stream = client.GetStream())
            {
                try
                {
                    // Headers, byte by byte up to the blank line, so a body that follows is left in the stream.
                    StringBuilder head = new();
                    while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
                    {
                        int b = stream.ReadByte();
                        if (b < 0) return;
                        head.Append((char)b);
                    }
                    string[] lines = head.ToString().Split("\r\n");
                    string[] request = lines[0].Split(' ');
                    string method = request[0], path = request.Length > 1 ? request[1] : "/";
                    int length = 0;
                    string contentType = "";
                    foreach (string line in lines)
                    {
                        if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) length = int.Parse(line[15..].Trim());
                        if (line.StartsWith("Content-Type:", StringComparison.OrdinalIgnoreCase)) contentType = line[13..].Trim();
                    }
                    byte[] body = new byte[length];
                    int read = 0;
                    while (read < length)
                    {
                        int n = stream.Read(body, read, length - read);
                        if (n <= 0) break;
                        read += n;
                    }

                    (string ContentType, byte[] Body)? reply = null;
                    if (method == "POST" && path == "/echo")
                    {
                        string received = Encoding.UTF8.GetString(body, 0, read);
                        string json = "{\"method\":\"POST\",\"contentType\":" + Quote(contentType) + ",\"body\":" + Quote(received) + "}";
                        reply = ("application/json", Encoding.UTF8.GetBytes(json));
                    }
                    else
                        lock (_routes)
                            if (_routes.TryGetValue(path, out var found)) reply = found;

                    string status = reply is null ? "404 Not Found" : "200 OK";
                    byte[] payload = reply?.Body ?? Encoding.UTF8.GetBytes("not found");
                    string headers = $"HTTP/1.1 {status}\r\nContent-Type: {reply?.ContentType ?? "text/plain"}\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n";
                    stream.Write(Encoding.ASCII.GetBytes(headers));
                    stream.Write(payload);
                }
                catch (IOException) { }
            }
        }

        private static string Quote(string text) => "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r") + "\"";

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            try { _loop.Wait(TimeSpan.FromSeconds(2)); } catch { }
        }
    }
}

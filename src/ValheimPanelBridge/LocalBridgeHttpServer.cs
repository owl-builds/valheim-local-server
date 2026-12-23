using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace ValheimPanelBridge
{
    /// <summary>
    /// Строго локальный (127.0.0.1) HTTP/1.1 JSON-сервер поверх TcpListener без зависимостей от http.sys / URLACL.
    /// </summary>
    internal sealed class LocalBridgeHttpServer : IDisposable
    {
        private readonly string _token;
        private readonly Func<string, string, string, string, Tuple<int, object>> _requestHandler;
        private readonly Action<string> _logError;
        private TcpListener _listener;
        private Thread _acceptThread;
        private volatile bool _running;

        public int Port { get; private set; }

        public LocalBridgeHttpServer(
            string token,
            Func<string, string, string, string, Tuple<int, object>> requestHandler,
            Action<string> logError)
        {
            _token = token;
            _requestHandler = requestHandler;
            _logError = logError;
        }

        public void Start(int preferredPort)
        {
            try
            {
                _listener = new TcpListener(IPAddress.Loopback, preferredPort);
                _listener.Start();
            }
            catch
            {
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
            }

            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _running = true;

            _acceptThread = new Thread(AcceptLoop)
            {
                Name = "ValheimPanelBridge.HttpAccept",
                IsBackground = true
            };
            _acceptThread.Start();
        }

        private void AcceptLoop()
        {
            while (_running)
            {
                TcpClient client = null;
                try
                {
                    client = _listener.AcceptTcpClient();
                }
                catch
                {
                    if (!_running) break;
                    Thread.Sleep(50);
                    continue;
                }

                ThreadPool.QueueUserWorkItem(_ => HandleClient(client));
            }
        }

        private void HandleClient(TcpClient client)
        {
            using (client)
            {
                try
                {
                    client.ReceiveTimeout = 5000;
                    client.SendTimeout = 10000;
                    using (var stream = client.GetStream())
                    {
                        var req = ReadHttpRequest(stream);
                        if (req == null) return;

                        if (!req.Headers.TryGetValue("x-bridge-token", out string providedToken) ||
                            !ConstantTimeEquals(providedToken, _token))
                        {
                            WriteJsonResponse(stream, 401, new Dictionary<string, object>
                            {
                                { "ok", false },
                                { "error", "Unauthorized: invalid or missing X-Bridge-Token" }
                            });
                            return;
                        }

                        var resp = _requestHandler(req.Method, req.Path, req.Query, req.Body);
                        WriteJsonResponse(stream, resp.Item1, resp.Item2);
                    }
                }
                catch (Exception ex)
                {
                    if (_running) _logError?.Invoke("Bridge HTTP error: " + ex.Message);
                }
            }
        }

        private sealed class HttpReq
        {
            public string Method;
            public string Path;
            public string Query = "";
            public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public string Body = "";
        }

        private static HttpReq ReadHttpRequest(NetworkStream stream)
        {
            // Читаем заголовок побайтово до \r\n\r\n (макс. 16 КБ)
            var headerMs = new MemoryStream();
            int match = 0;
            byte[] one = new byte[1];
            while (headerMs.Length < 16384)
            {
                int r = stream.Read(one, 0, 1);
                if (r <= 0) return null;
                byte b = one[0];
                headerMs.WriteByte(b);

                if ((match == 0 || match == 2) && b == '\r') match++;
                else if ((match == 1 || match == 3) && b == '\n') match++;
                else match = (b == '\r') ? 1 : 0;

                if (match == 4) break;
            }

            string headerText = Encoding.ASCII.GetString(headerMs.ToArray());
            string[] lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.None);
            if (lines.Length == 0) return null;

            string[] firstParts = lines[0].Split(' ');
            if (firstParts.Length < 2) return null;

            var req = new HttpReq
            {
                Method = firstParts[0].Trim().ToUpperInvariant(),
                Path = firstParts[1].Trim()
            };

            int qIdx = req.Path.IndexOf('?');
            if (qIdx >= 0)
            {
                req.Query = req.Path.Substring(qIdx + 1);
                req.Path = req.Path.Substring(0, qIdx);
            }

            int contentLength = 0;
            for (int i = 1; i < lines.Length; i++)
            {
                string ln = lines[i];
                if (string.IsNullOrEmpty(ln)) break;
                int colon = ln.IndexOf(':');
                if (colon <= 0) continue;
                string k = ln.Substring(0, colon).Trim();
                string v = ln.Substring(colon + 1).Trim();
                req.Headers[k] = v;
                if (string.Equals(k, "Content-Length", StringComparison.OrdinalIgnoreCase))
                    int.TryParse(v, out contentLength);
            }

            if (contentLength > 0)
            {
                if (contentLength > 65536) contentLength = 65536;
                byte[] bodyBuf = new byte[contentLength];
                int readTotal = 0;
                while (readTotal < contentLength)
                {
                    int n = stream.Read(bodyBuf, readTotal, contentLength - readTotal);
                    if (n <= 0) break;
                    readTotal += n;
                }
                req.Body = Encoding.UTF8.GetString(bodyBuf, 0, readTotal);
            }

            return req;
        }

        private static void WriteJsonResponse(NetworkStream stream, int statusCode, object payload)
        {
            string statusText = statusCode == 200 ? "OK"
                : statusCode == 400 ? "Bad Request"
                : statusCode == 401 ? "Unauthorized"
                : statusCode == 404 ? "Not Found"
                : statusCode == 409 ? "Conflict"
                : statusCode == 503 ? "Service Unavailable"
                : "Internal Server Error";

            byte[] bodyBytes = Encoding.UTF8.GetBytes(MiniJson.Serialize(payload));
            string header =
                "HTTP/1.1 " + statusCode + " " + statusText + "\r\n" +
                "Content-Type: application/json; charset=utf-8\r\n" +
                "Content-Length: " + bodyBytes.Length + "\r\n" +
                "Connection: close\r\n\r\n";

            byte[] headerBytes = Encoding.ASCII.GetBytes(header);
            stream.Write(headerBytes, 0, headerBytes.Length);
            stream.Write(bodyBytes, 0, bodyBytes.Length);
            stream.Flush();
        }

        private static bool ConstantTimeEquals(string a, string b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        public void Dispose()
        {
            _running = false;
            try { _listener?.Stop(); } catch { }
        }
    }
}

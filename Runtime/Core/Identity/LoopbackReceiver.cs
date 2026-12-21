#nullable enable
using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Krtuworks
{
    /// <summary>
    /// The one request the system browser sends back to the app (RFC 8252 §7.3): a listener on 127.0.0.1
    /// at a port the system picks, answering a small page and handing the address over. A connection that
    /// says nothing (a browser's idle pre-connect) is let go after <see cref="ReadTimeout"/> so the real request behind it is served.
    /// </summary>
    internal sealed class LoopbackReceiver : IDisposable
    {
        readonly TcpListener listener;
        internal int Port { get; }
        /// <summary>How long a connection may take to send its request line.</summary>
        internal TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);

        internal LoopbackReceiver()
        {
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        /// <summary>The request line's text read from the connection; null when it sent none in time, closed, or failed.</summary>
        async Task<string?> ReadRequestLineAsync(TcpClient client, CancellationToken cancel)
        {
            var stream = client.GetStream();
            var buffer = new byte[8192];
            var length = 0;
            var deadline = Task.Delay(ReadTimeout, cancel);
            while (length < buffer.Length)
            {
                var read = stream.ReadAsync(buffer, length, buffer.Length - length);
                // The token cannot abort a pending read on every runtime: the wait is ours, and closing the client ends the read.
                if (await Task.WhenAny(read, deadline) != read)
                {
                    client.Close();
                    try { await read; }
                    catch (Exception) { /* the read ended because the connection was closed */ }
                    return null;
                }
                int count;
                try { count = await read; }
                catch (Exception) { return null; }
                if (count <= 0) return null;
                length += count;
                var text = Encoding.ASCII.GetString(buffer, 0, length);
                var end = text.IndexOf("\r\n", StringComparison.Ordinal);
                if (end >= 0) return text.Substring(0, end);
            }
            return Encoding.ASCII.GetString(buffer, 0, length);
        }

        internal async Task<string> WaitAsync(CancellationToken cancel)
        {
            using (cancel.Register(() => listener.Stop()))
            {
                while (true)
                {
                    TcpClient client;
                    try { client = await listener.AcceptTcpClientAsync(); }
                    catch (Exception) when (cancel.IsCancellationRequested) { throw new OperationCanceledException(cancel); }
                    using (client)
                    {
                        string? line;
                        try { line = await ReadRequestLineAsync(client, cancel); }
                        catch (Exception) when (cancel.IsCancellationRequested) { throw new OperationCanceledException(cancel); }
                        if (cancel.IsCancellationRequested) throw new OperationCanceledException(cancel);
                        if (line == null) continue;
                        var parts = line.Split(' ');
                        var path = parts.Length > 1 ? parts[1] : "/";
                        var ours = path.StartsWith("/callback", StringComparison.Ordinal);
                        var page = ours
                            ? "<!doctype html><meta charset=utf-8><title>Krtuworks ID</title><body style=\"font-family:sans-serif;padding:3em\">You are signed in. You can close this window and go back to the game.</body>"
                            : "";
                        var head = ours ? "HTTP/1.1 200 OK" : "HTTP/1.1 404 Not Found";
                        var bytes = Encoding.UTF8.GetBytes($"{head}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {Encoding.UTF8.GetByteCount(page)}\r\nConnection: close\r\n\r\n{page}");
                        try { await client.GetStream().WriteAsync(bytes, 0, bytes.Length); }
                        catch (Exception) when (!ours) { /* the browser went away: nothing to answer */ }
                        if (ours) return $"http://127.0.0.1:{Port}{path}";
                    }
                }
            }
        }

        public void Dispose() => listener.Stop();
    }
}

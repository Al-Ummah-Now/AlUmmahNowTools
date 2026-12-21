using System.Net;
using System.Net.Sockets;

namespace AlUmmahNow.ToolsCore.Tests;

/// <summary>Local HTTP servers for tests that need a real sign-in server.</summary>
internal static class LoopbackServer
{
    /// <summary>
    /// A started listener on a free loopback port. The port is found with a throwaway socket and then listened on, and in
    /// that moment another test running at the same time may take it ("Address already in use"), so it tries another port.
    /// Shut it down with Close, not Stop: a Stop then a Dispose listens on the port again for a moment.
    /// </summary>
    public static (HttpListener Listener, Uri Address) Start()
    {
        for (var attempt = 0; ; attempt++)
        {
            int port;
            using (var probe = new TcpListener(IPAddress.Loopback, 0))
            {
                probe.Start();
                port = ((IPEndPoint)probe.LocalEndpoint).Port;
            }
            var address = new Uri($"http://127.0.0.1:{port}/");
            var listener = new HttpListener();
            listener.Prefixes.Add(address.AbsoluteUri);
            try
            {
                listener.Start();
                return (listener, address);
            }
            catch (HttpListenerException) when (attempt < 20)
            {
                listener.Close();
            }
        }
    }
}

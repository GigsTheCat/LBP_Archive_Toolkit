using System;
using System.Net.Http;

namespace LbpArchiveToolkit.Services
{
    public static class SharedHttpClientProvider
    {
        public static HttpClient Instance { get; } = new(new SocketsHttpHandler
        {
            MaxConnectionsPerServer = 10,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(15)
        })
        {
            Timeout = TimeSpan.FromMinutes(5)
        };
    }
}

using iTunes.SMTC.Logging;
using Makaretu.Dns;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace iTunes.SMTC.Remote
{
    internal sealed class RemoteMediaServer : IDisposable
    {
        private const string TAG = nameof(RemoteMediaServer);

        private static readonly Lazy<RemoteMediaServer> _instance = new(() => new RemoteMediaServer(), true);

        public static RemoteMediaServer Instance => _instance.Value;

        private readonly object _lock = new();
        private IDisposable _serverHandle;
        private ServiceDiscovery _mDnsDiscovery;

        public RemoteSessionManager SessionManager { get; } = new();

        public Uri ServiceUri { get; private set; }

        public bool IsRunning
        {
            get
            {
                lock (_lock)
                {
                    return _serverHandle != null;
                }
            }
        }

        public void Start()
        {
            lock (_lock)
            {
                if (_serverHandle != null)
                {
                    return;
                }

                try
                {
                    SessionManager.StartVolumeService();

                    var host = Host.CreateDefaultBuilder()
#if DEBUG || UNPACKAGEDDEBUG
                        .UseEnvironment(Environments.Development)
#endif
                        .ConfigureWebHost(builder =>
                        {
                            builder
                                .UseKestrel((context, serverOptions) =>
                                {
                                    serverOptions.Listen(IPAddress.Loopback, 0);
                                    serverOptions.ListenAnyIP(0, listenOptions =>
                                    {
                                        listenOptions.Protocols = HttpProtocols.Http1;
                                    });
                                    serverOptions.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(60);
                                    serverOptions.AllowSynchronousIO = true;
                                })
                                .ConfigureLogging((context, loggingBuilder) =>
                                {
                                    loggingBuilder.AddConsole();

                                    if (context.HostingEnvironment.IsDevelopment())
                                    {
                                        loggingBuilder.AddDebug();
                                    }
                                })
                                .UseShutdownTimeout(TimeSpan.FromSeconds(5))
                                .ConfigureServices((context, serviceCollection) =>
                                {
                                    serviceCollection
                                        .AddControllers()
                                        .AddJsonOptions(options =>
                                        {
                                            options.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
                                            options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
                                        });

                                    if (context.HostingEnvironment.IsDevelopment())
                                    {
                                        serviceCollection.AddEndpointsApiExplorer();
                                        serviceCollection.AddSwaggerGen();
                                    }

                                    serviceCollection.AddSingleton(SessionManager);
                                })
                                .Configure((context, app) =>
                                {
                                    app.UsePathBase("/api")
                                       .UseRouting()
                                       .UseEndpoints(ep =>
                                       {
                                           ep.MapControllers();
                                           ep.MapDefaultControllerRoute();
                                       });

                                    if (context.HostingEnvironment.IsDevelopment())
                                    {
                                        app.UseSwagger();
                                        app.UseSwaggerUI();
                                    }
                                });
                        });

                    _serverHandle = host.Start();

                    // Local server info
                    var ipAddr = GetLocalIPAddress() ?? IPAddress.Loopback;
                    var port = GetServerPort(_serverHandle as IHost);

                    if (_mDnsDiscovery != null)
                    {
                        _mDnsDiscovery.Unadvertise();
                    }
                    else
                    {
                        _mDnsDiscovery = new ServiceDiscovery();
                    }

                    // Keep service name/type compatible with MediaControllerRemote Android discovery
                    var service = new ServiceProfile("media-controller-remote", "_itunes-smtc._tcp", (ushort)port, [ipAddr]);
                    service.AddProperty("hostname", ipAddr.ToString());
                    service.AddProperty("port", port.ToString());
                    service.AddProperty("uri", "/api/am-remote");
                    service.AddProperty("machineName", Environment.MachineName);
                    service.AddProperty("displayName", $"Media Controller Helper ({Environment.MachineName})");

                    ServiceUri = new UriBuilder(Uri.UriSchemeHttp, ipAddr.ToString(), port).Uri;

                    _mDnsDiscovery.Advertise(service);
                }
                catch (Exception ex)
                {
                    Logger.Error(TAG, ex, "Error starting RemoteMediaServer");
                    StopLocked();
                }
            }
        }

        public void Stop()
        {
            lock (_lock)
            {
                StopLocked();
            }
        }

        private void StopLocked()
        {
            try
            {
                _mDnsDiscovery?.Unadvertise();
            }
            catch { }

            ServiceUri = null;

            try
            {
                _serverHandle?.Dispose();
            }
            catch { }

            _serverHandle = null;
            SessionManager.StopVolumeService();
        }

        private static IPAddress GetLocalIPAddress()
        {
            try
            {
                using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Unspecified);
                socket.Connect("8.8.8.8", 65530);
                var endpoint = socket.LocalEndPoint as IPEndPoint;
                return endpoint?.Address;
            }
            catch
            {
                return null;
            }
        }

        private static int GetServerPort(IHost host)
        {
            var serverSvc = host?.Services.GetService<IServer>();
            var localAddress = serverSvc?.Features?.Get<IServerAddressesFeature>()?.Addresses?.FirstOrDefault(addr =>
            {
                return addr.StartsWith("http://[::]:");
            });

            if (localAddress != null)
            {
                var portStr = localAddress.Split("http://[::]:").LastOrDefault();

                if (int.TryParse(portStr, out var port))
                {
                    return port;
                }
            }

            return 0;
        }

        public void Dispose()
        {
            Stop();
            _mDnsDiscovery?.Dispose();
            _mDnsDiscovery = null;
            SessionManager.Dispose();
        }
    }
}

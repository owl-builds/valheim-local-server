using System.Net;

namespace ValheimServerPanel.WebCompanion;

public sealed class WebCompanionHost : IDisposable
{
    private readonly WebCompanionOptions _options;
    private readonly AdminAuthService _auth;
    private readonly DiskDataReader _diskReader;
    private readonly NetworkDiscoveryService _networkService;
    private readonly BridgeProxyClient _bridgeClient;
    private readonly CompanionStateCoordinator _coordinator;
    private readonly HttpMiniServer _server;
    private readonly Action<string>? _logCallback;

    public IReadOnlyList<string> BoundEndpoints => _server.BoundEndpoints;
    public WebCompanionOptions Options => _options;
    public AdminAuthService Auth => _auth;
    public CompanionStateCoordinator Coordinator => _coordinator;
    public NetworkDiscoveryService NetworkService => _networkService;
    public int LoadedStaticAssetsCount => _server.LoadedStaticAssetsCount;

    public WebCompanionHost(WebCompanionOptions options, Action<string>? logCallback = null)
    {
        _options = options;
        _logCallback = logCallback;
        _auth = new AdminAuthService(options);
        _diskReader = new DiskDataReader(options.ProjectRoot);
        _networkService = new NetworkDiscoveryService();
        _bridgeClient = new BridgeProxyClient(options.ProjectRoot, _diskReader);
        _coordinator = new CompanionStateCoordinator(options, _diskReader, _networkService, _bridgeClient);
        _server = new HttpMiniServer(options, _auth, _coordinator);
    }

    public void Start()
    {
        var addresses = ResolveBindAddresses();
        _coordinator.Start();
        _server.Start(addresses);
        _logCallback?.Invoke($"Веб-пульт запущен: {string.Join(", ", _server.BoundEndpoints)}");
    }

    public async Task StopAsync()
    {
        await _server.StopAsync().ConfigureAwait(false);
        await _coordinator.StopAsync().ConfigureAwait(false);
        _logCallback?.Invoke("Веб-пульт остановлен.");
    }

    private List<IPAddress> ResolveBindAddresses()
    {
        if (_options.BindMode.Equals("all", StringComparison.OrdinalIgnoreCase) ||
            _options.BindMode == "0.0.0.0")
        {
            _logCallback?.Invoke("Предупреждение: режим bind=0.0.0.0 слушает все сетевые интерфейсы. Не открывайте порт в профиле Public и на роутере.");
            return new List<IPAddress> { IPAddress.Any };
        }

        if (_options.BindMode.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            return _networkService.GetAutoBindAddresses();
        }

        if (IPAddress.TryParse(_options.BindMode, out var ip))
        {
            return new List<IPAddress> { ip };
        }

        return _networkService.GetAutoBindAddresses();
    }

    public void Dispose()
    {
        _server.Dispose();
        _coordinator.Dispose();
        _bridgeClient.Dispose();
    }
}

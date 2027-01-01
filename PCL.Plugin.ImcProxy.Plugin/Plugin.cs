using PCL.Plugin.SDK;

namespace PCL.Plugin.ImcProxy;

public sealed class Plugin : IPclPlugin
{
    private IPluginContext? _context;
    private ImcProxyRuntime? _runtime;

    public Task StartAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        _context = context;
        var api = new ImcProxyApi();
        var runtime = new ImcProxyRuntime(context, api);
        _runtime = runtime;
        context.Ui.RegisterPage("imcproxy", "IMCProxy",
            () => new ControlPage(context, runtime, api).CreateView());
        context.Logger.Info("IMCProxy plugin started.");
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_runtime is not null)
        {
            await _runtime.StopAsync(cancellationToken);
        }
        _context?.Logger.Info("IMCProxy plugin stopped.");
        _context = null;
        _runtime = null;
    }
}

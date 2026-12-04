using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;

namespace SirenTriad.Runtime;

public sealed class IpcProvider : IDisposable
{
    public const int ProtocolVersion = 1;

    private readonly ICallGateProvider<int> apiVersion;
    private readonly ICallGateProvider<bool, object?> setAutoPlay;
    private readonly ICallGateProvider<object?> reset;
    private readonly ICallGateProvider<bool> isInMatch;
    private readonly ICallGateProvider<bool> isAutoPlay;
    private readonly ICallGateProvider<bool> needsAck;
    private readonly ICallGateProvider<string> getStatus;
    private readonly ICallGateProvider<string> getServiceUrl;
    private readonly ICallGateProvider<bool> getLegacyWireSides;

    public IpcProvider(IDalamudPluginInterface pi, MatchController controller, Configuration config)
    {
        apiVersion = pi.GetIpcProvider<int>("SirenTriad.ApiVersion");
        apiVersion.RegisterFunc(() => ProtocolVersion);

        setAutoPlay = pi.GetIpcProvider<bool, object?>("SirenTriad.SetAutoPlay");
        setAutoPlay.RegisterAction(controller.SetAutoPlay);

        reset = pi.GetIpcProvider<object?>("SirenTriad.Reset");
        reset.RegisterAction(controller.Reset);

        isInMatch = pi.GetIpcProvider<bool>("SirenTriad.IsInMatch");
        isInMatch.RegisterFunc(() => controller.Current != null);

        isAutoPlay = pi.GetIpcProvider<bool>("SirenTriad.IsAutoPlay");
        isAutoPlay.RegisterFunc(() => controller.AutoPlay);

        needsAck = pi.GetIpcProvider<bool>("SirenTriad.NeedsAck");
        needsAck.RegisterFunc(() => controller.NeedsAck);

        getStatus = pi.GetIpcProvider<string>("SirenTriad.GetStatus");
        getStatus.RegisterFunc(() => controller.Status);

        getServiceUrl = pi.GetIpcProvider<string>("SirenTriad.GetServiceUrl");
        getServiceUrl.RegisterFunc(() => config.ServiceUrl);

        getLegacyWireSides = pi.GetIpcProvider<bool>("SirenTriad.GetLegacyWireSides");
        getLegacyWireSides.RegisterFunc(() => config.LegacyWireSides);
    }

    public void Dispose()
    {
        apiVersion.UnregisterFunc();
        setAutoPlay.UnregisterAction();
        reset.UnregisterAction();
        isInMatch.UnregisterFunc();
        isAutoPlay.UnregisterFunc();
        needsAck.UnregisterFunc();
        getStatus.UnregisterFunc();
        getServiceUrl.UnregisterFunc();
        getLegacyWireSides.UnregisterFunc();
    }
}

using Microsoft.AspNetCore.Http;
using Shared.Models.Base;
using Shared.Models.Events;
using Shared.Models.Module;
using Shared.Models.Module.Interfaces;
using Shared.PlaywrightCore;
using Shared.Services;
using System.Collections.Generic;

namespace Phantom;

public class ModInit : IModuleLoaded, IModuleOnline
{
    public static ModuleConf conf;

    public List<ModuleOnlineItem> Invoke(HttpContext httpContext, RequestModel requestInfo, string host, OnlineEventsModel args)
    {
        if (Chromium.Status == PlaywrightStatus.disabled)
            return null;

        return new List<ModuleOnlineItem>()
        {
            new(conf)
        };
    }

    public void Loaded(InitspaceModel baseconf)
    {
        updateConf();
        EventListener.UpdateInitFile += updateConf;
        EventListener.OnlineApiQuality += onlineApiQuality;
        EventListener.ProxyApiCreateHttpRequest += Service.ProxyApiCreateHttpRequest;
    }

    public void Dispose()
    {
        EventListener.UpdateInitFile -= updateConf;
        EventListener.OnlineApiQuality -= onlineApiQuality;
        EventListener.ProxyApiCreateHttpRequest -= Service.ProxyApiCreateHttpRequest;
    }

    void updateConf()
    {
        // The old aport node can issue media URLs without their live CDN session.
        // theatre supplies the same catalogue together with WS session parameters.
        conf = ModuleInvoke.Init("Phantom", new ModuleConf("Phantom", "https://api.apbugall.org", "https://theatre.stravers.live", "22c8122334d050de1bfc97bd08aa5e", "", true)
        {
            enable = true,
            m4s = true, // 4k
            displayindex = 510,
            streamproxy = true,
            httpversion = 2,
            headers = Http.defaultFullHeaders
        });

        // Migrate only the discontinued default host. Keep custom partner
        // hosts and tokens untouched.
        if (conf.linkhost?.Contains("aport-as.allarknow.online", System.StringComparison.OrdinalIgnoreCase) == true &&
            conf.token == "22c8122334d050de1bfc97bd08aa5e")
            conf.linkhost = "https://theatre.stravers.live";

        conf.streamproxy = true;
    }

    string onlineApiQuality(EventOnlineApiQuality e)
    {
        return e.balanser == "phantom" ? " ~ 2160p" : null;
    }
}

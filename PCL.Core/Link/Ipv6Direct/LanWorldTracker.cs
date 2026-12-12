using System;
using System.Collections.Generic;
using System.Linq;

namespace PCL.Core.Link.Ipv6Direct;

/// <summary>按端口独立跟踪局域网世界。开房前优先保留已选世界，开房后只跟踪指定端口。</summary>
public sealed class LanWorldTracker
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(4.5);
    private readonly Dictionary<ushort, LanWorldInfo> _worlds = [];

    public LanWorldInfo? Selected { get; private set; }
    // 手动填写的服务器可能从不广播，此时不根据广播判断其可用性。
    public bool? Available { get; private set; }

    public void Update(DateTimeOffset now, ushort? pinnedPort, LanWorldInfo? announcement = null)
    {
        if (announcement is not null &&
            (!_worlds.TryGetValue(announcement.Port, out var previous) || previous.LastSeenUtc <= announcement.LastSeenUtc))
            _worlds[announcement.Port] = announcement;

        foreach (var (port, world) in _worlds)
            if (port != pinnedPort && now - world.LastSeenUtc > Timeout)
                _worlds.Remove(port);

        if (pinnedPort is { } target)
        {
            var world = _worlds.GetValueOrDefault(target);
            Available = world is null ? null : now - world.LastSeenUtc <= Timeout;
            Selected = Available == true ? world : null;
            return;
        }

        Selected = Selected is not null && _worlds.TryGetValue(Selected.Port, out var current)
            ? current
            : _worlds.Values.MaxBy(world => world.LastSeenUtc);
        Available = Selected is null ? null : true;
    }

    public void Clear()
    {
        _worlds.Clear();
        Selected = null;
        Available = null;
    }
}

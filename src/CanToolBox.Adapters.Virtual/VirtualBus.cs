using CanToolBox.Core;

namespace CanToolBox.Adapters.Virtual;

/// <summary>
/// An in-process CAN bus. Every frame one member sends reaches every other member,
/// in the same order for all of them, as on a real bus.
/// </summary>
public sealed class VirtualBus
{
    private readonly object _lock = new();
    private VirtualChannel[] _members = [];

    public VirtualBus(string name) => Name = name;

    public string Name { get; }

    public int MemberCount => Volatile.Read(ref _members).Length;

    internal void Join(VirtualChannel member)
    {
        lock (_lock) _members = [.. _members, member];
    }

    internal void Leave(VirtualChannel member)
    {
        lock (_lock) _members = _members.Where(m => !ReferenceEquals(m, member)).ToArray();
    }

    /// <summary>
    /// Puts a frame on the bus. The lock keeps one global order of frames across senders. Members that could
    /// not take the frame are told after the lock is released, so no status event is raised while it is held.
    /// </summary>
    internal void Transmit(VirtualChannel sender, CanFrame frame)
    {
        List<VirtualChannel>? refused = null;
        lock (_lock)
        {
            long now = HostClock.NowNs;
            foreach (VirtualChannel member in _members)
            {
                bool taken = true;
                if (ReferenceEquals(member, sender))
                {
                    if (member.Config.ReceiveOwnMessages)
                    {
                        taken = member.Deliver(frame with { Direction = FrameDirection.TxEcho, TimestampNs = now });
                    }
                }
                else
                {
                    taken = member.Deliver(frame with { Direction = FrameDirection.Rx, TimestampNs = now });
                }

                if (!taken) (refused ??= []).Add(member);
            }
        }

        if (refused is null) return;
        foreach (VirtualChannel member in refused) member.CountRefused();
    }
}

/// <summary>Named virtual buses shared by everything in the process.</summary>
public sealed class VirtualBusNetwork
{
    private readonly Dictionary<string, VirtualBus> _buses = new(StringComparer.OrdinalIgnoreCase);

    public static VirtualBusNetwork Shared { get; } = new();

    public VirtualBus GetOrCreate(string name)
    {
        lock (_buses)
        {
            if (!_buses.TryGetValue(name, out VirtualBus? bus))
            {
                bus = new VirtualBus(name);
                _buses.Add(name, bus);
            }

            return bus;
        }
    }
}

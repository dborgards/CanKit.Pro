using System;
using CanKit.Abstractions.API.Can;
using CanKit.Pro.RawCan;

namespace CanKit.Pro.CANopenFd;

/// <summary>
/// Opens CANopen FD devices (CiA 1301). Non-instantiable.
/// </summary>
/// <remarks>
/// The two ways of opening mirror <c>CanKit.Pro.CANopen</c>: on a bus, where the device owns a
/// bus service of its own, and on a bus service the caller shares with other devices or other
/// protocols.
/// </remarks>
public static class CanOpenFd
{
    /// <summary>
    /// Opens a device that owns a private <see cref="CanBusService"/> around
    /// <paramref name="bus"/>. Disposing the device disposes that service; the bus itself is not
    /// disposed. The bus has to be a CAN FD bus.
    /// </summary>
    /// <param name="bus">The bus the device sends and receives on.</param>
    /// <param name="nodeId">The node-ID, 01h to 7Fh.</param>
    /// <param name="options">Settings; the defaults when <see langword="null"/>.</param>
    /// <exception cref="ArgumentOutOfRangeException">The node-ID or a setting is out of range.</exception>
    public static ICanOpenFdNode OpenNode(ICanBus bus, byte nodeId, CanOpenFdNodeOptions? options = null)
    {
        if (bus is null) throw new ArgumentNullException(nameof(bus));
        var service = new CanBusService(bus);
        try
        {
            return new CanOpenFdNode(service, nodeId, options ?? new CanOpenFdNodeOptions(), ownsService: true, actor: null);
        }
        catch
        {
            service.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Opens a device on <paramref name="service"/>. Several devices may share one service, and a
    /// service may be shared with other protocols. The device is switched on by
    /// <see cref="ICanOpenFdNode.StartAsync"/>, after the handlers of its events are in place.
    /// </summary>
    /// <param name="service">The bus service the device sends and receives on.</param>
    /// <param name="nodeId">The node-ID, 01h to 7Fh.</param>
    /// <param name="options">Settings; the defaults when <see langword="null"/>.</param>
    /// <param name="leaveOpen"><see langword="false"/> to dispose <paramref name="service"/> with the
    /// device. A device that could not be opened has taken nothing over: the service stays open and
    /// with the caller.</param>
    /// <exception cref="ArgumentOutOfRangeException">The node-ID or a setting is out of range.</exception>
    public static ICanOpenFdNode OpenNode(ICanBusService service, byte nodeId, CanOpenFdNodeOptions? options = null, bool leaveOpen = true)
    {
        if (service is null) throw new ArgumentNullException(nameof(service));
        return new CanOpenFdNode(service, nodeId, options ?? new CanOpenFdNodeOptions(), ownsService: !leaveOpen, actor: null);
    }
}

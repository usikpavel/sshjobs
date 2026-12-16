using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using SshJobs.Features.Server;
using TUnit.Assertions;
using TUnit.Core;

namespace SshJobs.Tests;

[NotInParallel]
public sealed class PortOwnerTests
{
    [Test]
    public async Task Finds_Current_Process_On_Listening_Port()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // PortOwner uses the Windows IP helper API.
        }

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var owner = PortOwner.Find(port);

            await Assert.That(owner is not null).IsTrue();
            await Assert.That(owner!.Pid).IsEqualTo(Environment.ProcessId);
            await Assert.That(owner.Name).IsEqualTo(Process.GetCurrentProcess().ProcessName);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Test]
    public async Task Returns_Null_When_Nothing_Listens()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // PortOwner uses the Windows IP helper API.
        }

        int port;
        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start();
            port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        await Assert.That(PortOwner.Find(port) is null).IsTrue();
    }

    [Test]
    public async Task Recognizes_Address_In_Use_Wrapped_In_IoException()
    {
        var exception = new IOException(
            "Failed to bind to address http://127.0.0.1:10118: address already in use.",
            new SocketException((int)SocketError.AddressAlreadyInUse));

        await Assert.That(PortConflict.IsAddressInUse(exception)).IsTrue();
    }

    [Test]
    public async Task Ignores_Other_Bind_Errors()
    {
        var exception = new IOException(
            "Failed to bind to address http://127.0.0.1:10118: permission denied",
            new SocketException((int)SocketError.AccessDenied));

        await Assert.That(PortConflict.IsAddressInUse(exception)).IsFalse();
    }
}

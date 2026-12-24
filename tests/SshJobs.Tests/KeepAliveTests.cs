using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using SshJobs.Features.Server;
using TUnit.Assertions;
using TUnit.Core;

namespace SshJobs.Tests;

public sealed class KeepAliveTests
{
    [Test]
    public async Task Idle_connection_is_not_closed_immediately()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(o =>
        {
            o.Listen(IPAddress.Loopback, 0);
            o.Limits.KeepAliveTimeout = ServerHost.KeepAliveTimeout;
        });
        await using var app = builder.Build();
        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.First();
            var port = new Uri(address).Port;

            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port);
            await Task.Delay(1200);
            var closedByServer = client.Client.Poll(0, SelectMode.SelectRead) && client.Available == 0;

            await Assert.That(closedByServer).IsFalse();
        }
        finally
        {
            await app.StopAsync();
        }
    }
}

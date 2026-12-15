using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;

namespace CanToolBox.Integration.Server;

/// <summary>The MCP server over a pair of streams: stdin and stdout for <c>cantoolbox mcp</c>, which Claude Code or Claude Desktop start.</summary>
public static class McpStdio
{
    /// <summary>Serves MCP until <paramref name="input"/> ends or <paramref name="cancellationToken"/> fires. Nothing else may write to <paramref name="output"/>.</summary>
    public static async Task RunAsync(IToolBoxHost host, Stream input, Stream output, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        HostApplicationBuilder builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { ApplicationName = "cantoolbox-mcp" });
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(host);
        builder.Services
            .AddMcpServer(o =>
            {
                o.ServerInfo = new Implementation { Name = "CANbus Tool Box", Version = HeadlessHost.Version };
                o.ServerInstructions = McpTools.Instructions;
            })
            .WithStreamServerTransport(input, output)
            .WithTools<McpTools>()
            .WithResources<McpResources>();
        using IHost app = builder.Build();
        IHostApplicationLifetime lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
        await app.StartAsync(cancellationToken).ConfigureAwait(false);
        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (lifetime.ApplicationStopping.Register(() => stopping.TrySetResult()))
        using (cancellationToken.Register(() => stopping.TrySetResult()))
        {
            await stopping.Task.ConfigureAwait(false);
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            await app.StopAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // A tool call that would not end in time is cut off.
        }
    }
}

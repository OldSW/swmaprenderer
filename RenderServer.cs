using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace SwMapRenderer;

/// <summary>
/// The <c>--serve</c> mode: an HTTP server that runs the process's configuration on demand. One
/// render starts as soon as it is listening, and each <c>POST /render</c> starts another.
///
/// Renders run one at a time. A trigger that arrives while one is in flight is answered 409
/// instead of queued, because a queue would run the same configuration again for every press
/// and a pyramid run is far too slow to pile up behind.
///
/// The request returns as soon as the render has started, and the render's own output goes to
/// the console. Nothing waits on it: a caller that needs to know when it finished has to watch
/// the output or the console.
/// </summary>
public sealed class RenderServer
{
    private const string RenderPath = "/render";

    private readonly Action _render;

    // 1 while a render is in flight. Claimed with Interlocked so two triggers cannot both start one.
    private int _rendering;

    private RenderServer(Action render) => _render = render;

    /// <summary>
    /// Serves on <paramref name="url"/> until the process is stopped, which for a console
    /// application means Ctrl+C. <paramref name="render"/> is one full run and must handle its own
    /// failures, or they are reported and the server carries on.
    /// </summary>
    public static async Task RunAsync(string url, Action render)
    {
        var server = new RenderServer(render);

        // The slim builder, with logging cleared: the server's own console lines are the ones
        // worth reading, and the framework's startup banner would bury them.
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls(url);

        var app = builder.Build();

        // MapPost means a GET gets 405 and an unknown path 404, both from routing. A GET would
        // otherwise be able to start a render from a browser prefetch or a crawler.
        app.MapPost(RenderPath, () => server.TryStartRender()
            ? Results.Text("Render started. Progress is on the server's console.\n", "text/plain", statusCode: 202)
            : Results.Text("A render is already running. Try again when it has finished.\n", "text/plain", statusCode: 409));

        await app.StartAsync();

        Console.WriteLine($"Serving     : {url.TrimEnd('/')}{RenderPath} (POST to render)");

        // After the listener is up rather than before, so a request that arrives during the start
        // render gets a clear 409 instead of finding nothing listening.
        server.TryStartRender();

        await app.WaitForShutdownAsync();
    }

    /// <summary>Starts a render unless one is already running. Returns false when it was refused.</summary>
    private bool TryStartRender()
    {
        if (Interlocked.CompareExchange(ref _rendering, 1, 0) != 0)
            return false;

        Console.WriteLine($"Render      : started {DateTime.Now:HH:mm:ss}");

        Task.Run(() =>
        {
            try
            {
                _render();
            }
            catch (Exception e)
            {
                // The render callback reports the failures it knows how to describe. Anything else
                // is unexpected, and it must not vanish into an unobserved task.
                Console.Error.WriteLine($"error: render failed: {e}");
            }
            finally
            {
                Interlocked.Exchange(ref _rendering, 0);
                Console.WriteLine($"Render      : finished {DateTime.Now:HH:mm:ss}");
            }
        });

        return true;
    }
}

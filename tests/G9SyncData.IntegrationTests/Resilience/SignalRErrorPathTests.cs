using System.Collections.Concurrent;
using G9SyncData.Client.Runs;
using G9SyncData.Protocol;
using G9SyncData.Server.Auth;
using G9SyncData.Server.Model;
using G9SyncData.Server.Pipeline;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using G9SyncData.Client.SignalR;
using G9SyncData.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using static G9SyncData.IntegrationTests.Infrastructure.TestSchema;

namespace G9SyncData.IntegrationTests.Resilience;

/// <summary>
///     How the real transport says what went wrong. A device decides from the code alone whether to try again, so each failure must
///     carry the right one: a server that is not there is worth retrying, a refused credential is not (retrying it only hammers the
///     server until the user signs in again), and a server's internal failure is retryable but must not carry its internals.
/// </summary>
public sealed class SignalRErrorPathTests(ITestOutputHelper output)
{
    [PostgresFact]
    public async Task A_server_that_is_not_there_is_a_retryable_network_failure()
    {
        await using var harness = await SyncHarness.CreateAsync(output);
        await using var client = await harness.CreateClientAsync(
            configure: o => (o.MaxRetries, o.RetryBaseDelay) = (1, TimeSpan.FromMilliseconds(20)),
            transportFactory: () => new G9CSignalRSyncTransport(new G9CSignalRSyncTransportOptions
            {
                Url = "http://127.0.0.1:9/g9sync",          // discard port: nothing listens
                ConnectTimeout = TimeSpan.FromSeconds(3)
            }, NullLogger<G9CSignalRSyncTransport>.Instance));
        await client.Engine.SubscribeAsync("sites");

        var result = await client.SyncAsync();

        Assert.Equal(G9ESyncOutcome.Failed, result.Outcome);
        Assert.Equal(G9SyncErrorCodes.NetworkFailure, result.Error?.Code);
        Assert.True(result.Error!.Retryable);
    }

    [PostgresFact]
    public async Task A_refused_credential_is_unauthorized_and_not_retried()
    {
        var refused = 0;
        await using var harness = await SyncHarness.CreateAsync(output, transport: SyncTransportKind.SignalR, pipeline: app => app.Use(async (context, next) =>
        {
            var token = context.Request.Headers.Authorization.ToString();
            if (string.IsNullOrEmpty(token)) token = "Bearer " + context.Request.Query["access_token"];
            if (token != "Bearer good")
            {
                Interlocked.Increment(ref refused);
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            await next();
        }));

        string? credential = "bad";
        await using var client = await harness.CreateClientAsync(
            configure: o => (o.MaxRetries, o.RetryBaseDelay) = (3, TimeSpan.FromMilliseconds(20)),
            transportFactory: () => new G9CSignalRSyncTransport(new G9CSignalRSyncTransportOptions
            {
                Url = harness.HubUrl!,
                AccessTokenProvider = () => Task.FromResult<string?>(credential)
            }, NullLogger<G9CSignalRSyncTransport>.Instance));
        await client.Engine.SubscribeAsync("sites");

        var result = await client.SyncAsync();
        Assert.Equal(G9ESyncOutcome.Failed, result.Outcome);
        Assert.Equal(G9SyncErrorCodes.Unauthorized, result.Error?.Code);
        Assert.False(result.Error!.Retryable);
        Assert.Equal(1, refused);   // asked once: three retries of a refused credential would only hammer the server

        // Signed in again: the same transport goes through.
        credential = "good";
        await client.SyncOkAsync();
    }

    [PostgresFact]
    public async Task An_unexpected_server_failure_is_a_retryable_server_error_that_carries_none_of_its_internals()
    {
        await using var harness = await SyncHarness.CreateAsync(output, transport: SyncTransportKind.SignalR, server: s => s.AddValidator<ThrowingPotValidator>());
        var site = Guid.NewGuid();
        await harness.InsertSiteAsync(site, "North");
        await using var client = await harness.CreateClientAsync(configure: o => (o.MaxRetries, o.RetryBaseDelay) = (1, TimeSpan.FromMilliseconds(20)));
        await client.Engine.SubscribeAsync("sites");
        await client.Engine.SubscribeAsync("site-pots", SitePots(site));
        await client.SyncOkAsync();
        await client.ExecAsync("INSERT INTO Pot (Id, SiteId, Code, Status, IsDeleted) VALUES ($p0, $p1, 'X', 0, 0)", Key(Guid.NewGuid()), Key(site));

        var result = await client.SyncAsync();

        Assert.Equal(G9ESyncOutcome.Failed, result.Outcome);
        Assert.Equal(G9SyncErrorCodes.ServerError, result.Error?.Code);
        Assert.True(result.Error!.Retryable);
        Assert.DoesNotContain(ThrowingPotValidator.Message, result.Error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(InvalidOperationException), result.Error.ToString(), StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task A_push_cut_off_by_its_device_ends_with_a_warning_not_an_error()
    {
        // An app killed mid-push (the reference app's QA, 2026-12-09): the hub rethrew the cancellation and SignalR's dispatcher logged
        // «Failed to invoke hub method 'Push'» at Error. A caller that is gone is a normal end: a warning, and nothing rethrown (ADR-0096).
        var logs = new CapturingLoggerProvider();
        await using var harness = await SyncHarness.CreateAsync(output, transport: SyncTransportKind.SignalR, server: s =>
        {
            s.Services.AddSingleton<ILoggerProvider>(logs);
            s.AddValidator<HangingPotValidator>();
        });
        var site = Guid.NewGuid();
        await harness.InsertSiteAsync(site, "North");
        await using var client = await harness.CreateClientAsync(configure: o => (o.MaxRetries, o.RetryBaseDelay) = (0, TimeSpan.FromMilliseconds(20)));
        await client.Engine.SubscribeAsync("sites");
        await client.Engine.SubscribeAsync("site-pots", SitePots(site));
        await client.SyncOkAsync();
        await client.ExecAsync("INSERT INTO Pot (Id, SiteId, Code, Status, IsDeleted) VALUES ($p0, $p1, 'X', 0, 0)", Key(Guid.NewGuid()), Key(site));

        HangingPotValidator.Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = client.SyncAsync();
        await HangingPotValidator.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await ((G9CSignalRSyncTransport)client.Transport).DisposeAsync();   // the device is gone
        _ = await run;

        for (var i = 0; i < 100 && !logs.Has(LogLevel.Warning, 21103); i++) await Task.Delay(100);
        Assert.True(logs.Has(LogLevel.Warning, 21103), "The hub did not report the abandoned push.");
        await Task.Delay(500);   // the dispatcher logs after the hub method returns
        Assert.Empty(logs.AtLeast(LogLevel.Error));
        Assert.Equal(0L, await harness.ScalarServerAsync<long>("""SELECT count(*) FROM farm."Pot" WHERE "Code" = 'X'"""));
    }

    [PostgresFact]
    public async Task A_hello_cut_off_by_its_device_ends_with_a_warning_not_an_error()
    {
        // 1.5.36 ended an abandoned Hello quietly in the guard and then dereferenced the null answer in Hello itself: a
        // NullReferenceException logged «Failed to invoke hub method 'Hello'» at Error (the reference app's device, app killed mid-sync).
        var logs = new CapturingLoggerProvider();
        await using var harness = await SyncHarness.CreateAsync(output, transport: SyncTransportKind.SignalR, server: s =>
        {
            s.Services.AddSingleton<ILoggerProvider>(logs);
            s.AddConnectGate<HangingConnectGate>();
        });
        await using var client = await harness.CreateClientAsync(configure: o => (o.MaxRetries, o.RetryBaseDelay) = (0, TimeSpan.FromMilliseconds(20)));
        await client.Engine.SubscribeAsync("sites");

        HangingConnectGate.Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = client.SyncAsync();
        await HangingConnectGate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await ((G9CSignalRSyncTransport)client.Transport).DisposeAsync();   // the device is gone while Hello runs
        _ = await run;

        for (var i = 0; i < 100 && !logs.Has(LogLevel.Warning, 21103); i++) await Task.Delay(100);
        Assert.True(logs.Has(LogLevel.Warning, 21103), "The hub did not report the abandoned Hello.");
        await Task.Delay(500);   // the dispatcher logs after the hub method returns
        Assert.Empty(logs.AtLeast(LogLevel.Error));
    }

    /// <summary>Holds a Hello until its caller is gone (armed by setting <see cref="Entered" />).</summary>
    private sealed class HangingConnectGate : IG9SyncConnectGate
    {
        public static TaskCompletionSource? Entered { get; set; }

        public async ValueTask<G9DtSyncError?> CheckAsync(G9CSyncCaller caller, G9DtHelloRequest request, CancellationToken cancellationToken)
        {
            if (Entered is not { } entered) return null;
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return null;
        }
    }

    /// <summary>Holds a push until its caller is gone.</summary>
    private sealed class HangingPotValidator : IG9UploadValidator
    {
        public static TaskCompletionSource Entered { get; set; } = new();

        public bool AppliesTo(G9CSyncServerTable table) => table.LogicalName == "farm.Pot";

        public async ValueTask ValidateAsync(G9CUploadStepContext context, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }

    /// <summary>Every server log line at Warning or above, from every category (SignalR's own included).</summary>
    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<(string Category, LogLevel Level, int EventId, string Text)> _lines = new();

        public bool Has(LogLevel level, int eventId) => _lines.Any(l => l.Level == level && l.EventId == eventId);

        public IReadOnlyList<string> AtLeast(LogLevel level) => _lines.Where(l => l.Level >= level).Select(l => $"{l.Category} {l.EventId}: {l.Text}").ToList();

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Logger(CapturingLoggerProvider owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel)) owner._lines.Enqueue((category, logLevel, eventId.Id, formatter(state, exception) + (exception is null ? "" : " " + exception.GetType().Name)));
            }
        }
    }

    [PostgresFact]
    public async Task A_change_handler_that_throws_on_the_device_does_not_break_the_connection()
    {
        await using var harness = await SyncHarness.CreateAsync(output, transport: SyncTransportKind.SignalR);
        var site = Guid.NewGuid();
        await harness.InsertSiteAsync(site, "North");
        await using var client = await harness.CreateClientAsync();
        await client.Engine.SubscribeAsync("sites");
        await client.Engine.SubscribeAsync("site-pots", SitePots(site));
        await client.SyncOkAsync();

        var pokes = 0;
        client.Transport.ChangesAvailable += _ =>
        {
            Interlocked.Increment(ref pokes);
            throw new InvalidOperationException("an app's handler failed");
        };

        await harness.InsertPotAsync(Guid.NewGuid(), site, "POKED");
        for (var i = 0; i < 100 && Volatile.Read(ref pokes) == 0; i++) await Task.Delay(100);

        Assert.True(pokes > 0, "No poke arrived; the test proves nothing.");
        Assert.True(client.Transport.IsConnected);
        await client.SyncOkAsync();
        Assert.Equal(1L, await client.CountAsync("Pot"));
    }
}

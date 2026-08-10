using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TelegramBotPlatform.Infrastructure;
using TelegramBotPlatform.Infrastructure.Models;

namespace TelegramBotPlatform.UnitTests;

/// <summary>
/// The model provider's named client must not regain <c>IHttpClientFactory</c>'s default loggers.
/// <para>
/// The reason differs from the Telegram pair's, and the difference is why this asserts what it does. A bot
/// token rides in the request <em>path</em>, so there the test can look for the token itself. A model
/// credential rides in an <c>Authorization</c> header, which the default handlers do not log — so "the key
/// did not appear" would pass with the loggers fully enabled and prove nothing. What is asserted instead is
/// the property that actually holds the line: this client writes <b>no request logs at all</b>. That way the
/// guarantee is a property of the registration rather than of what the default handler happens to log in
/// this version of the library, and a future version that started logging headers would not quietly defeat
/// it.
/// </para>
/// </summary>
public sealed class ModelHttpClientLoggingTests
{
    private const string ApiKey = "sk-SUPER-SECRET-MODEL-KEY";

    [Fact]
    public async Task TheModelHttpClient_WritesNoRequestLogs()
    {
        var sink = new CapturingLoggerProvider();
        var client = CreateClient(nameof(OpenAIModelProvider), sink, services => services.AddModelHttpClient());

        await CallWithCredential(client);

        Assert.Empty(sink.Messages);
    }

    [Fact]
    public async Task AnUnconfiguredHttpClient_DoesLogTheRequest_ProvingTheTestWouldCatchARegression()
    {
        // Guards the guard: if RemoveAllLoggers were dropped from the model client, the assertion above has
        // to actually start failing.
        var sink = new CapturingLoggerProvider();
        var client = CreateClient("unprotected", sink);

        await CallWithCredential(client);

        Assert.NotEmpty(sink.Messages);
    }

    [Fact]
    public async Task TheModelHttpClient_NeverLogsTheCredential_EvenWhereItWouldBeVisible()
    {
        // The header is the real transport, but a gateway URL carrying a key as a query parameter is the
        // shape that would leak through a URI logger — so the scan is run against the worst case rather
        // than only the expected one.
        var sink = new CapturingLoggerProvider();
        var client = CreateClient(nameof(OpenAIModelProvider), sink, services => services.AddModelHttpClient());

        await client.GetAsync(
            new Uri($"https://api.openai.com/v1/chat/completions?key={ApiKey}"),
            TestContext.Current.CancellationToken);

        Assert.DoesNotContain(sink.Messages, message => message.Contains(ApiKey, StringComparison.Ordinal));
    }

    private static Task<HttpResponseMessage> CallWithCredential(HttpClient client)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/chat/completions");
        request.Headers.Add("Authorization", $"Bearer {ApiKey}");

        return client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private static HttpClient CreateClient(
        string clientName, ILoggerProvider sink, Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging(logging =>
        {
            logging.SetMinimumLevel(LogLevel.Trace);
            logging.AddProvider(sink);
        });

        configure?.Invoke(services);

        // A stub primary handler keeps the call inside the process; it does not alter the logging setup.
        services.AddHttpClient(clientName).ConfigurePrimaryHttpMessageHandler(() => new StubHandler());

        return services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>().CreateClient(clientName);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly List<string> _messages = [];

        public IReadOnlyList<string> Messages
        {
            get
            {
                lock (_messages)
                {
                    return _messages.ToArray();
                }
            }
        }

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(_messages);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(List<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull
            {
                Record(state.ToString());

                return null;
            }

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                Record(formatter(state, exception));

            private void Record(string? message)
            {
                if (message is null)
                {
                    return;
                }

                lock (messages)
                {
                    messages.Add(message);
                }
            }
        }
    }
}
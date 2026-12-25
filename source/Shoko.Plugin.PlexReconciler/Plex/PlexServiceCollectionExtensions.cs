using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Shoko.Plugin.PlexReconciler.Plex;

public static class PlexServiceCollectionExtensions
{
    /// <summary>
    /// Registers the named <see cref="HttpClient"/> (<see cref="PlexClient.HttpClientName"/>) with an infinite client
    /// timeout so <see cref="PlexClient"/> enforces its own per-request timeouts
    /// (<see cref="PlexClient.DefaultReadTimeout"/> and <see cref="PlexClient.DefaultWriteTimeout"/>), and registers
    /// <see cref="IPlexClient"/> and <see cref="IPlexPositions"/>, one <see cref="PlexClient"/> backed by <see cref="IHttpClientFactory"/>. A response body over
    /// <see cref="PlexClient.MaxResponseBytes"/> fails the request as a <see cref="PlexException"/>.
    /// </summary>
    public static IHttpClientBuilder AddPlexClient(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        var builder = services.AddHttpClient(PlexClient.HttpClientName, client =>
        {
            client.Timeout = Timeout.InfiniteTimeSpan;
            // Without a cap a server could answer with a body that fills memory (the default is 2 GB).
            client.MaxResponseContentBufferSize = PlexClient.MaxResponseBytes;
        }).ConfigurePrimaryHttpMessageHandler(CreatePrimaryHandler);
        services.TryAddSingleton(sp => new PlexClient(
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<Func<PlexConnection>>()));
        services.TryAddSingleton<IPlexClient>(sp => sp.GetRequiredService<PlexClient>());
        services.TryAddSingleton<IPlexPositions>(sp => sp.GetRequiredService<PlexClient>());
        return builder;
    }

    /// <summary>
    /// Registers <see cref="PlexClient"/> and its named <see cref="HttpClient"/>, reading <see cref="PlexConnection"/>
    /// dynamically from <paramref name="connectionFactory"/> on each request.
    /// </summary>
    public static IHttpClientBuilder AddPlexClient(
        this IServiceCollection services,
        Func<IServiceProvider, PlexConnection> connectionFactory)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(connectionFactory);
        services.TryAddSingleton<Func<PlexConnection>>(sp => () => connectionFactory(sp));
        return services.AddPlexClient();
    }

    /// <summary>
    /// Registers <see cref="IPlexOAuthClient"/> as a typed <see cref="HttpClient"/> for <c>https://plex.tv/</c> that
    /// buffers at most <see cref="PlexOAuthClient.MaxResponseBytes"/> of a response.
    /// </summary>
    public static IHttpClientBuilder AddPlexOAuthClient(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.AddHttpClient<IPlexOAuthClient, PlexOAuthClient>(client =>
        {
            client.BaseAddress = PlexOAuthClient.BaseAddress;
            client.Timeout = PlexOAuthClient.DefaultTimeout;
            client.MaxResponseContentBufferSize = PlexOAuthClient.MaxResponseBytes;
        }).ConfigurePrimaryHttpMessageHandler(CreatePrimaryHandler);
    }

    /// <summary>
    /// Redirects are not followed: a redirect would carry the <c>X-Plex-Token</c> header to whatever host the
    /// response names. A 3xx answer surfaces as a <see cref="PlexException"/> of kind
    /// <see cref="PlexFailureKind.Redirect"/> instead.
    /// </summary>
    private static SocketsHttpHandler CreatePrimaryHandler() => new() { AllowAutoRedirect = false };
}

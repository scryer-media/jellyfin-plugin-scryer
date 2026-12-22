using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Scryer;
using Jellyfin.Plugin.Scryer.AndroidTv;
using Jellyfin.Plugin.Scryer.Api;
using Jellyfin.Plugin.Scryer.Configuration;
using Jellyfin.Plugin.Scryer.OAuth;
using Jellyfin.Plugin.Scryer.Services;
using Jellyfin.Plugin.Scryer.WebInjection;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

var tests = new (string Name, Func<Task> Run)[]
{
#if NET10_0_OR_GREATER
    ("native search preserves Jellyfin results and scopes Scryer matches to the caller", NativeIntegrationTests.SearchAsync),
    ("native recommendations isolate users and avoid shared provider caches", NativeIntegrationTests.RecommendationsAsync),
#endif
    ("trusted Jellyfin actor canonicalizes and rejects ambiguity", TrustedActorAsync),
    ("configuration derives only the exact callback", ConfigurationAsync),
    ("OAuth metadata enforces the fixed contract", MetadataAsync),
    ("web injection preserves original response bytes", WebInjectionPreservesBytesAsync),
    ("token exchange accepts only exact library scope sets", TokenExchangeAsync),
    ("PKCE is RFC 7636 S256", PkceAsync),
    ("Jellyfin link GraphQL request and response are fixed", JellyfinLinkAsync),
    ("stable failure mapping is browser-safe", FailureMappingAsync),
    ("controllers reject untrusted actors and report unlinked accounts", ControllerActorAndUnlinkedAsync),
    ("controllers reject bounded invalid input before GraphQL", ControllerInputBoundsAsync),
    ("disabled feature filters reject direct endpoints", DisabledFeatureAsync),
    ("GraphQL normalizes upstream protocol failures", GraphqlProtocolFailuresAsync),
    ("GraphQL maps bounded Scryer capabilities", CapabilityMappingAsync),
    ("watch-history recommendations use fixed bounded GraphQL", TitleRecommendationsAsync),
    ("manageable libraries and direct title adds use fixed GraphQL", DirectCatalogAddAsync),
    ("calendar title posters use fixed bounded GraphQL batches", CalendarTitlePostersAsync),
    ("Android TV discovery rails are typed, ordered, and globally deduplicated", AndroidTvDiscoveryAsync),
    ("Android TV default actions prefer direct add and support request-only users", AndroidTvActionsAsync),
    ("Android TV channel uses isolated stable IDs, daily cache keys, and container stubs", AndroidTvChannelAsync),
    ("the Android TV channel is inert until the administrator opts in", AndroidTvChannelDisabledAsync),
    ("Android TV discovery is bounded before Jellyfin stores it", AndroidTvChannelLimitsAsync),
    ("Android TV guidance cards say why they were published", AndroidTvChannelLogsGuidanceAsync),
    ("Android TV guidance cards never answer a folder query and roll the cache key until content returns", AndroidTvChannelGuidanceIsRootOnlyAsync),
    ("channel cleanup retracts the rows 0.1.14.0 wrote and spares the channel entity", AndroidTvChannelCleanupAsync),
    ("Android TV action journal is durable, bounded, and isolated by Jellyfin user", AndroidTvActionJournalAsync),
    ("Android TV favorite worker retains success, rolls back failure, and suppresses duplicates", AndroidTvFavoriteWorkerAsync),
    ("detached revoke journal survives restart discovery, promotion, and cleanup", DetachedRevokeJournalAsync),
    ("retiring a detached issued family preserves the current family", DetachedRetirementPreservesCurrentAsync),
    ("detached revoke deletion failure retains its tombstone", DetachedDeletionFailureAsync),
    ("disconnect fails closed when detached state cannot be read", DisconnectDetachedReadFailureAsync),
    ("disconnect fails closed on a corrupt encrypted detached record", DisconnectCorruptDetachedRecordAsync),
    ("OAuth flow binds callback and finalize to one browser and initiating user", OAuthFlowBindingAsync),
    ("OAuth flow rejects expired and malformed callbacks while consuming callback errors", OAuthFlowExpiryAndCallbackHandlingAsync),
    ("OAuth browser DTOs and failures redact credential material", OAuthRedactionAsync),
    ("link persistence is pending before link and retires on activation failure", PendingLinkOrderingAsync),
    ("library-only grants activate anonymously without linking", AnonymousActivationAsync),
    ("encrypted token store isolates two Jellyfin users", TokenStoreUserIsolationAsync),
    ("version 2 grants migrate to version 3 with linked scope", TokenStoreVersionMigrationAsync),
    ("the plugin key ring persists grants across a restart", PersistedKeyRingSurvivesRestartAsync),
    ("an undecryptable grant is quarantined, never deleted", UndecryptableGrantIsQuarantinedAsync),
    ("per-user refresh is single-flight and persists rotation before lease publication", SingleFlightRefreshAsync),
    ("refresh preserves the grant's exact scope", RefreshScopePreservationAsync),
    ("failed rotated-token persistence quarantines the issued family without releasing a lease", FailedRefreshPersistenceAsync),
};

var failures = new List<string>();
foreach (var (name, run) in tests)
{
    try
    {
        await run();
        Console.WriteLine($"PASS {name}");
    }
    catch (Exception error)
    {
        failures.Add($"FAIL {name}: {error.Message}");
    }
}

foreach (var failure in failures)
{
    Console.Error.WriteLine(failure);
}

return failures.Count == 0 ? 0 : 1;

static Task TrustedActorAsync()
{
    var userId = "01234567-89AB-CDEF-0123-456789ABCDEF";
    var trusted = Principal(userId, "false");
    Assert.True(TrustedJellyfinActor.TryGetUserId(trusted, out var canonical));
    Assert.Equal("0123456789abcdef0123456789abcdef", canonical);

    Assert.False(TrustedJellyfinActor.TryGetUserId(Principal(userId, "true"), out _));
    Assert.False(TrustedJellyfinActor.TryGetUserId(Principal(Guid.Empty.ToString("D"), "false"), out _));
    Assert.False(TrustedJellyfinActor.TryGetUserId(Principal("not-a-guid", "false"), out _));

    var ambiguous = new ClaimsPrincipal(new[]
    {
        Identity(userId, "false"),
        Identity("11111111-1111-1111-1111-111111111111", "false"),
    });
    Assert.False(TrustedJellyfinActor.TryGetUserId(ambiguous, out _));

    var splitClaims = new ClaimsPrincipal(new[]
    {
        new ClaimsIdentity(new[] { new Claim("Jellyfin-UserId", userId) }, "test"),
        new ClaimsIdentity(new[] { new Claim("Jellyfin-IsApiKey", "false") }, "test"),
    });
    Assert.False(TrustedJellyfinActor.TryGetUserId(splitClaims, out _));
    return Task.CompletedTask;
}

static Task ConfigurationAsync()
{
    var configuration = ValidPluginConfiguration();
    var validation = ScryerConfigurationValidator.Validate(configuration);
    Assert.True(validation.IsValid);
    Assert.Equal("https://jellyfin.example.test/base/Scryer/Auth/Callback", validation.CallbackUri);

    configuration.JellyfinPublicBaseUrl = "https://jellyfin.example.test/base?bad=true";
    Assert.False(ScryerConfigurationValidator.Validate(configuration).IsValid);

    configuration = ValidPluginConfiguration();
    configuration.ScryerPublicBaseUrl = "http://scryer.example.test";
    Assert.False(ScryerConfigurationValidator.Validate(configuration).IsValid);
    return Task.CompletedTask;
}

static async Task MetadataAsync()
{
    var configuration = ValidOAuthConfiguration();
    var handler = new RecordingHandler(_ => JsonResponse(ValidMetadataJson()));
    var client = new ScryerOAuthMetadataClient(handler);
    var result = await client.DiscoverAsync(configuration, CancellationToken.None);
    Assert.True(result.IsSuccess, result.Failure?.Code.ToString());
    Assert.Equal("https://scryer.example.test/oauth/authorize", result.Value!.AuthorizationEndpoint.AbsoluteUri.TrimEnd('/'));
    Assert.Equal("http://127.0.0.1:41111/base/oauth/token", result.Value.TokenEndpoint.AbsoluteUri.TrimEnd('/'));
    Assert.Equal("/base/.well-known/oauth-authorization-server", handler.Requests.Single().RequestUri!.AbsolutePath);

    var copiedPageConfiguration = ValidPluginConfiguration();
    copiedPageConfiguration.ScryerPublicBaseUrl = "https://scryer.example.test/system/users";
    var copiedPageResult = await client.DiscoverAsync(
        ScryerOAuthConfiguration.FromPluginConfiguration(copiedPageConfiguration).Value!,
        CancellationToken.None);
    Assert.True(copiedPageResult.IsSuccess, copiedPageResult.Failure?.Code.ToString());
    Assert.Equal("https://scryer.example.test/oauth/authorize", copiedPageResult.Value!.AuthorizationEndpoint.AbsoluteUri.TrimEnd('/'));

    var badHandler = new RecordingHandler(_ => JsonResponse(ValidMetadataJson(tokenEndpoint: "https://evil.example.test/oauth/token")));
    var incompatible = await new ScryerOAuthMetadataClient(badHandler).DiscoverAsync(configuration, CancellationToken.None);
    Assert.False(incompatible.IsSuccess);
    Assert.Equal(ScryerFailureCode.ScryerIncompatible, incompatible.Failure!.Code);

    // Diagnostics must separate a misrouted well-known path from a real contract mismatch.
    var contractProbe = await new ScryerOAuthMetadataClient(badHandler).DiscoverWithObservationAsync(configuration, CancellationToken.None);
    Assert.Equal(ScryerFailureCode.ScryerIncompatible, contractProbe.Result.Failure!.Code);
    Assert.Equal(200, contractProbe.HttpStatus);
    Assert.True(contractProbe.ResponseIsJson == true);
    Assert.Equal("inconsistent_endpoint", contractProbe.ContractProblem!.Code);
    Assert.Equal("token_endpoint", contractProbe.ContractProblem.Subject);

    // Scryer derives its issuer from its own public URL setting or from the request's Host and
    // X-Forwarded-Proto headers, so behind a reverse proxy it matches neither configured URL.
    // Credentials still only ever go to the configured internal authority.
    foreach (var (origin, basePath) in new[]
    {
        ("http://scryer.example.test", string.Empty),
        ("http://scryer:8080", string.Empty),
        ("https://other-name.example.test", "/scryer")
    })
    {
        var proxied = await new ScryerOAuthMetadataClient(new RecordingHandler(
            _ => JsonResponse(ValidMetadataJson(origin: origin, basePath: basePath)))).DiscoverWithObservationAsync(configuration, CancellationToken.None);
        Assert.True(proxied.Result.IsSuccess, origin + ": " + proxied.ContractProblem?.Code);
        Assert.Equal("https://scryer.example.test/oauth/authorize", proxied.Result.Value!.AuthorizationEndpoint.AbsoluteUri);
        Assert.Equal("http://127.0.0.1:41111/base/oauth/token", proxied.Result.Value.TokenEndpoint.AbsoluteUri);
        Assert.Equal("http://127.0.0.1:41111/base/oauth/revoke", proxied.Result.Value.RevocationEndpoint.AbsoluteUri);
    }

    var olderScryer = await new ScryerOAuthMetadataClient(new RecordingHandler(
        _ => JsonResponse(ValidMetadataJson(scopes: """["library"]""")))).DiscoverWithObservationAsync(configuration, CancellationToken.None);
    Assert.Equal(ScryerFailureCode.ScryerIncompatible, olderScryer.Result.Failure!.Code);
    Assert.Equal("missing_capability", olderScryer.ContractProblem!.Code);
    Assert.Equal("scopes_supported: jellyfin-link", olderScryer.ContractProblem.Subject);

    var proxyProbe = await new ScryerOAuthMetadataClient(new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
    {
        Content = new StringContent("<html><body>Scryer</body></html>", Encoding.UTF8, "text/html")
    })).DiscoverWithObservationAsync(configuration, CancellationToken.None);
    Assert.False(proxyProbe.Result.IsSuccess);
    Assert.Equal(200, proxyProbe.HttpStatus);
    Assert.True(proxyProbe.ResponseIsJson == false);

    var offlineProbe = await new ScryerOAuthMetadataClient(new RecordingHandler(
        _ => throw new HttpRequestException("connection refused"))).DiscoverWithObservationAsync(configuration, CancellationToken.None);
    Assert.Equal(ScryerFailureCode.ScryerOffline, offlineProbe.Result.Failure!.Code);
    Assert.True(offlineProbe.HttpStatus is null);
}

static Task WebInjectionPreservesBytesAsync()
{
    var prefix = new byte[] { 0xff, 0xfe, 0x80 };
    var shell = Encoding.ASCII.GetBytes("<HTML><body>Jellyfin</BODY>");
    var suffix = new byte[] { 0x81, 0x00 };
    var original = prefix.Concat(shell).Concat(suffix).ToArray();

    var result = HtmlScriptInjector.Inject(original);
    Assert.True(result.Injected);
    Assert.True(result.Content.AsSpan(0, prefix.Length).SequenceEqual(prefix));
    Assert.True(result.Content.AsSpan(result.Content.Length - suffix.Length).SequenceEqual(suffix));
    Assert.Contains($"data-scryer-loader=\"{HtmlScriptInjector.LoaderVersion}\"", Encoding.ASCII.GetString(result.Content));

    var secondPass = HtmlScriptInjector.Inject(result.Content);
    Assert.True(secondPass.AlreadyPresent);
    Assert.True(secondPass.Content.SequenceEqual(result.Content));
    return Task.CompletedTask;
}

static async Task TokenExchangeAsync()
{
    var configuration = ValidOAuthConfiguration();
    var handler = new RecordingHandler(_ => JsonResponse(TokenJson("library jellyfin-link")));
    var client = new ScryerOAuthMetadataClient(handler);
    var metadata = FixedMetadata(configuration);
    var exchange = await client.ExchangeAuthorizationCodeAsync(metadata, configuration, "code", "verifier", CancellationToken.None);
    Assert.True(exchange.IsSuccess, exchange.Failure?.Code.ToString());
    Assert.Equal("library jellyfin-link", exchange.Value!.Scope);
    var form = handler.Requests.Single().Content!;
    Assert.Contains("grant_type=authorization_code", form);
    Assert.Contains("redirect_uri=https%3A%2F%2Fjellyfin.example.test%2Fbase%2FScryer%2FAuth%2FCallback", form);
    Assert.Contains("code_verifier=verifier", form);

    var libraryOnly = await new ScryerOAuthMetadataClient(new RecordingHandler(_ => JsonResponse(TokenJson("library"))))
        .ExchangeAuthorizationCodeAsync(metadata, configuration, "code", "verifier", CancellationToken.None);
    Assert.True(libraryOnly.IsSuccess, libraryOnly.Failure?.Code.ToString());
    Assert.Equal("library", libraryOnly.Value!.Scope);

    foreach (var scope in new[] { "jellyfin-link", "library jellyfin-link admin", "library library" })
    {
        var rejected = await new ScryerOAuthMetadataClient(new RecordingHandler(_ => JsonResponse(TokenJson(scope))))
            .ExchangeAuthorizationCodeAsync(metadata, configuration, "code", "verifier", CancellationToken.None);
        Assert.False(rejected.IsSuccess);
        Assert.Equal(ScryerFailureCode.InvalidResponse, rejected.Failure!.Code);
    }
}

static Task PkceAsync()
{
    var pair = ScryerPkce.Create();
    Assert.True(pair.Verifier.Length is >= 43 and <= 128);
    Assert.True(pair.Verifier.All(IsPkceCharacter));
    var expected = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(pair.Verifier)));
    Assert.Equal(expected, pair.Challenge);
    Assert.False(pair.ToString().Contains(pair.Verifier, StringComparison.Ordinal));
    return Task.CompletedTask;
}

static async Task JellyfinLinkAsync()
{
    const string jellyfinUserId = "0123456789abcdef0123456789abcdef";
    var handler = new RecordingHandler(_ => JsonResponse(JsonSerializer.Serialize(new
    {
        data = new
        {
            linkCurrentOAuthJellyfinAccount = new
            {
                id = "link",
                userId = "scryer-user",
                provider = "JELLYFIN",
                externalUserId = jellyfinUserId,
                status = "ACTIVE",
            },
        },
    })));
    var service = new ScryerJellyfinLinkService(new SingleClientFactory(handler));
    var linked = await service.LinkAsync(ValidOAuthConfiguration(), jellyfinUserId, new ScryerAccessTokenLease("access-token", DateTimeOffset.UtcNow.AddMinutes(5)), CancellationToken.None);
    Assert.True(linked.IsSuccess, linked.Failure?.Code.ToString());
    var request = handler.Requests.Single();
    Assert.Equal("/base/graphql", request.RequestUri!.AbsolutePath);
    Assert.Equal("Bearer", request.Authorization!.Scheme);
    Assert.Equal("access-token", request.Authorization.Parameter);
    using var body = JsonDocument.Parse(request.Content!);
    Assert.Equal("ScryerLinkCurrentOAuthJellyfinAccount", body.RootElement.GetProperty("operationName").GetString());
    Assert.Equal(jellyfinUserId, body.RootElement.GetProperty("variables").GetProperty("jellyfinUserId").GetString());
    Assert.Contains("linkCurrentOAuthJellyfinAccount(jellyfinUserId: $jellyfinUserId)", body.RootElement.GetProperty("query").GetString()!);
    Assert.False(body.RootElement.GetProperty("query").GetString()!.Contains("idempotency", StringComparison.OrdinalIgnoreCase));

    var malformed = new ScryerJellyfinLinkService(new SingleClientFactory(new RecordingHandler(_ => JsonResponse("{\"data\":{\"linkCurrentOAuthJellyfinAccount\":{\"id\":\"link\",\"userId\":\"scryer-user\",\"provider\":\"JELLYFIN\",\"externalUserId\":\"wrong\",\"status\":\"ACTIVE\"}}}"))));
    var rejected = await malformed.LinkAsync(ValidOAuthConfiguration(), jellyfinUserId, new ScryerAccessTokenLease("access-token", DateTimeOffset.UtcNow.AddMinutes(5)), CancellationToken.None);
    Assert.False(rejected.IsSuccess);
    Assert.Equal(ScryerFailureCode.InvalidResponse, rejected.Failure!.Code);
}

static Task FailureMappingAsync()
{
    var result = ScryerFailureHttpMapper.ToActionResult(new ScryerFailure(ScryerFailureCode.RequestConflict, "sensitive upstream detail"));
    Assert.Equal(409, result.StatusCode);
    var response = Assert.IsType<ScryerFailureResponse>(result.Value);
    Assert.Equal("request_conflict", response.Code);
    Assert.Equal("The request conflicts with the current Scryer state.", response.Message);
    Assert.False(response.Message.Contains("sensitive", StringComparison.OrdinalIgnoreCase));
    return Task.CompletedTask;
}

static async Task ControllerActorAndUnlinkedAsync()
{
    var service = new ScryerGraphqlService(new FixedConfigurationProvider(ValidOAuthConfiguration()), new RecordingSession(), new RecordingHandler(_ => throw new InvalidOperationException("Untrusted actor reached GraphQL.")));
    foreach (var actor in new[]
    {
        new ClaimsPrincipal(),
        Principal("01234567-89ab-cdef-0123-456789abcdef", "true"),
        new ClaimsPrincipal(new[]
        {
            Identity("01234567-89ab-cdef-0123-456789abcdef", "false"),
            Identity("11111111-1111-1111-1111-111111111111", "false"),
        }),
    })
    {
        var result = await Controller(new DiscoveryController(service), actor).GetTrending(CancellationToken.None);
        Assert.IsType<UnauthorizedResult>(result.Result);
    }

    var unlinked = await Controller(new DiscoveryController(service), Principal("01234567-89ab-cdef-0123-456789abcdef", "false")).GetTrending(CancellationToken.None);
    var failure = Assert.IsType<ObjectResult>(unlinked.Result);
    Assert.Equal(401, failure.StatusCode);
    Assert.Equal("not_connected", Assert.IsType<ScryerFailureResponse>(failure.Value).Code);
}

static async Task ControllerInputBoundsAsync()
{
    var handler = new RecordingHandler(_ => throw new InvalidOperationException("Invalid input reached GraphQL."));
    var service = new ScryerGraphqlService(new FixedConfigurationProvider(ValidOAuthConfiguration()), new TokenSession(), handler);
    var actor = Principal("01234567-89ab-cdef-0123-456789abcdef", "false");

    var search = await Controller(new DiscoveryController(service), actor).Search(new string('x', 257), 51, CancellationToken.None);
    var recommendations = await Controller(new DiscoveryController(service), actor).GetMoreLikeThis("unsupported", "1", 20, CancellationToken.None);
    var calendarTooShort = await Controller(new CalendarController(service), actor).GetUpcoming(0, CancellationToken.None);
    var calendarTooLong = await Controller(new CalendarController(service), actor).GetUpcoming(63, CancellationToken.None);
    var downloadsTooEarly = await Controller(new DownloadsController(service), actor).GetQueue(-1, CancellationToken.None);
    var downloadsTooLate = await Controller(new DownloadsController(service), actor).GetHistory(10_001, CancellationToken.None);
    var request = await Controller(new RequestsController(service), actor).Create(new SubmitRequestDto
    {
        LibraryId = "library",
        Title = "Title",
        ExternalIds = [new ExternalIdDto { Source = "tmdb", Value = "1" }],
        Year = 1799,
    }, CancellationToken.None);
    var add = await Controller(new CatalogController(service), actor).AddTitle(new AddTitleDto
    {
        LibraryId = "library",
        Title = "Title",
        ExternalIds = [new ExternalIdDto { Source = "tmdb", Value = "1" }],
        Year = 1799,
    }, CancellationToken.None);

    Assert.Equal(400, Assert.IsType<ObjectResult>(search.Result).StatusCode);
    Assert.Equal(400, Assert.IsType<ObjectResult>(recommendations.Result).StatusCode);
    Assert.Equal(400, Assert.IsType<ObjectResult>(calendarTooShort.Result).StatusCode);
    Assert.Equal(400, Assert.IsType<ObjectResult>(calendarTooLong.Result).StatusCode);
    Assert.Equal(400, Assert.IsType<ObjectResult>(downloadsTooEarly.Result).StatusCode);
    Assert.Equal(400, Assert.IsType<ObjectResult>(downloadsTooLate.Result).StatusCode);
    Assert.Equal(400, Assert.IsType<ObjectResult>(request.Result).StatusCode);
    Assert.Equal(400, Assert.IsType<ObjectResult>(add.Result).StatusCode);
    Assert.Equal(0, handler.Requests.Count);
}

static Task DisabledFeatureAsync()
{
    var context = new ActionExecutingContext(
        new ActionContext(new DefaultHttpContext(), new RouteData(), new ActionDescriptor(), new ModelStateDictionary()),
        [],
        new Dictionary<string, object?>(),
        new object());
    new ScryerFeatureAttribute(ScryerFeature.Discovery).OnActionExecuting(context);
    var rejected = Assert.IsType<NotFoundObjectResult>(context.Result);
    using var payload = JsonDocument.Parse(JsonSerializer.Serialize(rejected.Value));
    Assert.Equal("feature_disabled", payload.RootElement.GetProperty("code").GetString());
    return Task.CompletedTask;
}

static async Task GraphqlProtocolFailuresAsync()
{
    await AssertGraphqlFailureAsync(new HttpResponseMessage(HttpStatusCode.Unauthorized), ScryerFailureCode.AuthorizationExpired);
    await AssertGraphqlFailureAsync(new HttpResponseMessage(HttpStatusCode.Forbidden), ScryerFailureCode.PermissionDenied);
    await AssertGraphqlFailureAsync(new HttpResponseMessage(HttpStatusCode.TooManyRequests), ScryerFailureCode.RateLimited);
    await AssertGraphqlFailureAsync(new HttpResponseMessage(HttpStatusCode.BadGateway), ScryerFailureCode.ScryerOffline);
    await AssertGraphqlFailureAsync(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("not json", Encoding.UTF8, "application/json") }, ScryerFailureCode.InvalidResponse);
    await AssertGraphqlFailureAsync(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>upstream error</html>", Encoding.UTF8, "text/html") }, ScryerFailureCode.InvalidResponse);
}

static async Task AssertGraphqlFailureAsync(HttpResponseMessage response, ScryerFailureCode expected)
{
    var service = new ScryerGraphqlService(new FixedConfigurationProvider(ValidOAuthConfiguration()), new TokenSession(), new RecordingHandler(_ => response));
    var result = await service.GetDiscoveryHomeCardsAsync("0123456789abcdef0123456789abcdef", CancellationToken.None);
    Assert.False(result.IsSuccess);
    Assert.Equal(expected, result.Failure!.Code);
}

static async Task CapabilityMappingAsync()
{
    var service = new ScryerGraphqlService(
        new FixedConfigurationProvider(ValidOAuthConfiguration()),
        new TokenSession(),
        new RecordingHandler(_ => JsonResponse("""{"data":{"me":{"id":"scryer-user","username":"member","appPermissions":["REQUEST","REQUEST"],"libraryPermissions":[{"libraryId":"library-b","permissions":["VIEW"]},{"libraryId":"library-a","permissions":["REQUEST","AUTO_APPROVE_REQUESTS","MANAGE_TITLES"]},{"libraryId":"library-a","permissions":["VIEW"]}]}}}""")));
    var result = await service.GetCapabilitySnapshotAsync("0123456789abcdef0123456789abcdef", CancellationToken.None);
    Assert.True(result.IsSuccess, result.Failure?.Code.ToString());
    Assert.True(result.Value!.AppPermissions.SequenceEqual(new[] { "REQUEST" }, StringComparer.Ordinal));
    Assert.Equal("library-a", result.Value.Libraries[0].LibraryId);
    Assert.True(result.Value.Libraries[0].CanView);
    Assert.True(result.Value.Libraries[0].CanRequest);
    Assert.True(result.Value.Libraries[0].CanAutoApproveRequests);
    Assert.True(result.Value.Libraries[0].CanManageTitles);
    Assert.Equal("library-b", result.Value.Libraries[1].LibraryId);
    Assert.True(result.Value.Libraries[1].CanView);
    Assert.False(result.Value.Libraries[1].CanRequest);
}

static async Task TitleRecommendationsAsync()
{
    var handler = new RecordingHandler(_ => JsonResponse("""{"data":{"titlesByExternalIds":[{"id":"title-1","name":"Watched","moreLikeThis":[{"id":"item-1","targetKey":"tmdb:movie:2","targetKind":"MOVIE","displayTitle":"Similar","year":2026,"posterUrl":"/images/media/poster/w250"}]}]}}"""));
    var service = new ScryerGraphqlService(new FixedConfigurationProvider(ValidOAuthConfiguration()), new TokenSession(), handler);

    var result = await service.GetTitleRecommendationsAsync("0123456789abcdef0123456789abcdef", "tmdb_movie", "1", 20, CancellationToken.None);

    Assert.True(result.IsSuccess, result.Failure?.Code.ToString());
    Assert.Equal("Watched", result.Value![0].GetProperty("name").GetString());
    using var request = JsonDocument.Parse(handler.Requests.Single().Content!);
    Assert.Equal("ScryerTitleRecommendations", request.RootElement.GetProperty("operationName").GetString());
    Assert.Equal("tmdb_movie", request.RootElement.GetProperty("variables").GetProperty("source").GetString());
    Assert.Equal("1", request.RootElement.GetProperty("variables").GetProperty("values")[0].GetString());
    Assert.Equal(20, request.RootElement.GetProperty("variables").GetProperty("limit").GetInt32());
    Assert.Contains("moreLikeThis(limit: $limit)", request.RootElement.GetProperty("query").GetString()!);
}

static async Task DirectCatalogAddAsync()
{
    var libraryHandler = new RecordingHandler(_ => JsonResponse("""{"data":{"libraries":[{"id":"library-1","facet":"MOVIE","name":"Movies","slug":"movies","isDefault":true,"qualityProfileId":"profile-1","roots":[{"id":"root-1","path":"/movies","isDefault":true}]}]}}"""));
    var libraryService = new ScryerGraphqlService(new FixedConfigurationProvider(ValidOAuthConfiguration()), new TokenSession(), libraryHandler);
    var libraries = await libraryService.GetManageableLibrariesAsync("0123456789abcdef0123456789abcdef", "MOVIE", CancellationToken.None);
    Assert.True(libraries.IsSuccess, libraries.Failure?.Code.ToString());
    using (var request = JsonDocument.Parse(libraryHandler.Requests.Single().Content!))
    {
        Assert.Equal("ScryerManageableLibraries", request.RootElement.GetProperty("operationName").GetString());
        Assert.Equal("MOVIE", request.RootElement.GetProperty("variables").GetProperty("facet").GetString());
        Assert.Contains("permission: MANAGE_TITLES", request.RootElement.GetProperty("query").GetString()!);
    }

    var addHandler = new RecordingHandler(_ => JsonResponse("""{"data":{"addTitle":{"title":{"id":"title-1","name":"Added","libraryId":"library-1","facet":"MOVIE","monitored":true},"metadataHydrationState":"PENDING","reusedExistingTitle":false}}}"""));
    var addService = new ScryerGraphqlService(new FixedConfigurationProvider(ValidOAuthConfiguration()), new TokenSession(), addHandler);
    var result = await Controller(new CatalogController(addService), Principal("01234567-89ab-cdef-0123-456789abcdef", "false")).AddTitle(new AddTitleDto
    {
        LibraryId = "library-1",
        Facet = "MOVIE",
        Title = "Added",
        ExternalIds = [new ExternalIdDto { Source = "tmdb", Value = "42" }],
        Year = 2026,
        QualityProfileId = "profile-1",
        MonitorType = "MONITORED",
    }, CancellationToken.None);
    Assert.IsType<OkObjectResult>(result.Result);
    using var addRequest = JsonDocument.Parse(addHandler.Requests.Single().Content!);
    Assert.Equal("ScryerAddTitle", addRequest.RootElement.GetProperty("operationName").GetString());
    Assert.Contains("addTitle(input: $input)", addRequest.RootElement.GetProperty("query").GetString()!);
    var input = addRequest.RootElement.GetProperty("variables").GetProperty("input");
    Assert.Equal("library-1", input.GetProperty("libraryId").GetString());
    Assert.True(input.GetProperty("monitored").GetBoolean());
    Assert.Equal("tmdb", input.GetProperty("externalIds")[0].GetProperty("source").GetString());
    Assert.Equal("profile-1", input.GetProperty("options").GetProperty("qualityProfileId").GetString());
}

static async Task CalendarTitlePostersAsync()
{
    var handler = new RecordingHandler(_ => JsonResponse("""{"data":{"t0":{"id":"title-1","posterUrl":"/images/media/title-1/w250"},"t1":{"id":"title-2","posterUrl":null}}}"""));
    var service = new ScryerGraphqlService(new FixedConfigurationProvider(ValidOAuthConfiguration()), new TokenSession(), handler);

    var result = await service.GetTitlePostersAsync(
        "0123456789abcdef0123456789abcdef",
        new[] { "title-1", "title-2", "title-1" },
        CancellationToken.None);

    Assert.True(result.IsSuccess, result.Failure?.Code.ToString());
    Assert.Equal("/images/media/title-1/w250", result.Value!["title-1"]);
    Assert.Equal(null, result.Value["title-2"]);
    using var request = JsonDocument.Parse(handler.Requests.Single().Content!);
    Assert.Equal("ScryerTitlePosters", request.RootElement.GetProperty("operationName").GetString());
    Assert.Equal("title-1", request.RootElement.GetProperty("variables").GetProperty("id0").GetString());
    Assert.Equal("title-2", request.RootElement.GetProperty("variables").GetProperty("id1").GetString());
    Assert.Equal("title-1", request.RootElement.GetProperty("variables").GetProperty("id2").GetString());
    Assert.Contains("t15: title(id: $id15)", request.RootElement.GetProperty("query").GetString()!);
}

static async Task AndroidTvDiscoveryAsync()
{
    var responses = new Queue<string>(new[]
    {
        """[{"data":{"titlesByExternalIds":[]}},{"data":{"titlesByExternalIds":[{"id":"seed","name":"Watched","facet":"MOVIE","externalIds":[{"source":"tmdb_movie","value":"99"}],"moreLikeThis":[{"id":"one","targetKey":"tmdb:movie:1","targetKind":"MOVIE","displayTitle":"First","year":2026,"posterUrl":"https://scryer.example.test/first.avif"},{"id":"duplicate","targetKey":"tmdb:movie:2","targetKind":"MOVIE","displayTitle":"Duplicate","year":2025,"posterUrl":null},{"id":"anime","targetKey":"tvdb:series:299497","targetKind":"series","contentType":"anime","displayTitle":"Orphans","year":2015,"posterUrl":null,"externalIds":[{"source":"tvdb","kind":"series","id":"299497"},{"source":"anidb","kind":"anime","id":"11372"},{"source":"","kind":"x","id":"1"}]}]}]}}]""",
        """{"data":{"discoveryHomeCards":{"canViewPersonalized":true,"heroItem":null,"publicSections":[{"sectionId":"public","title":"Public","items":[{"id":"duplicate","targetKey":"tmdb:movie:2","targetKind":"MOVIE","displayTitle":"Duplicate","year":2025,"posterUrl":null},{"id":"three","targetKey":"tvdb:series:3","targetKind":"SERIES","displayTitle":"Third","year":2024,"posterUrl":null}]}],"personalizedSections":[{"sectionId":"personal","title":"For You","items":[{"id":"four","targetKey":"tmdb:movie:4","targetKind":"MOVIE","displayTitle":"Fourth","year":2023,"posterUrl":"/images/four.avif"}]}]}}}"""
    });
    var handler = new RecordingHandler(_ => JsonResponse(responses.Dequeue()));
    var service = new ScryerGraphqlService(new FixedConfigurationProvider(ValidOAuthConfiguration()), new TokenSession(), handler);
    var seeds = new[]
    {
        new ScryerRecommendationSeed("Watched", "MOVIE", new Dictionary<string, string> { ["tmdb"] = "99" })
    };

    var result = await service.GetAndroidTvDiscoveryAsync("0123456789abcdef0123456789abcdef", seeds, CancellationToken.None);

    Assert.True(result.IsSuccess, result.Failure?.Message);
    Assert.True(result.Value!.Select(rail => rail.Title).SequenceEqual(new[] { "More like Watched", "For You", "Public" }));
    Assert.True(result.Value!.SelectMany(rail => rail.Items).Select(item => item.TargetKey)
        .SequenceEqual(new[] { "tmdb:movie:1", "tmdb:movie:2", "tvdb:series:299497", "tmdb:movie:4", "tvdb:series:3" }));
    Assert.Equal("https://scryer.example.test/images/four.avif", result.Value![1].Items[0].PosterUrl);
    // A recommendation names an anime as a plain series; its content type is what the row is
    // published under, and the ids it was matched on travel with it (the blank one dropped).
    var animeItem = result.Value![0].Items[2];
    Assert.Equal("ANIME", animeItem.TargetKind);
    Assert.Equal(2, animeItem.ExternalIds!.Count);
    Assert.Equal("anidb", animeItem.ExternalIds[1].Source);
    Assert.Equal("11372", animeItem.ExternalIds[1].Value);
    Assert.Equal(null, result.Value![1].Items[0].ExternalIds!.Count == 0 ? null : "home cards carry no ids");
    Assert.Equal(2, handler.Requests.Count);
    using var recommendationBatch = JsonDocument.Parse(handler.Requests[0].Content!);
    Assert.Equal(JsonValueKind.Array, recommendationBatch.RootElement.ValueKind);
    Assert.Equal(2, recommendationBatch.RootElement.GetArrayLength());
    Assert.Equal("tmdb", recommendationBatch.RootElement[0].GetProperty("variables").GetProperty("source").GetString());
    Assert.Equal("tmdb_movie", recommendationBatch.RootElement[1].GetProperty("variables").GetProperty("source").GetString());
    // A "More like ..." rail holds five titles: enough to be useful, small enough that twenty of
    // them per user still fit comfortably inside the channel's title budget on the Jellyfin server.
    Assert.Equal(ScryerAndroidTvLimits.ItemsPerRecommendationRail, recommendationBatch.RootElement[0].GetProperty("variables").GetProperty("limit").GetInt32());
    Assert.Equal(5, ScryerAndroidTvLimits.ItemsPerRecommendationRail);

    // Scryer meters every operation in a batch against the caller's API quota, so the seeds are
    // grouped into one operation per external-id namespace: twenty series seeds carrying tvdb,
    // tmdb and imdb ids are eight operations of twenty values, not 160 operations of one value.
    // Seeds past the twentieth are dropped rather than failing the rail set.
    var batchHandler = new RecordingHandler(request =>
    {
        var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
        if (body.TrimStart().StartsWith('['))
        {
            using var operations = JsonDocument.Parse(body);
            return JsonResponse("[" + string.Join(",", Enumerable.Repeat("""{"data":{"titlesByExternalIds":[]}}""", operations.RootElement.GetArrayLength())) + "]");
        }

        return JsonResponse("""{"data":{"discoveryHomeCards":{"canViewPersonalized":false,"heroItem":null,"publicSections":[],"personalizedSections":[]}}}""");
    });
    var batchService = new ScryerGraphqlService(new FixedConfigurationProvider(ValidOAuthConfiguration()), new TokenSession(), batchHandler);
    var manySeeds = Enumerable.Range(0, 25).Select(index => new ScryerRecommendationSeed(
        "Series " + index,
        "SERIES",
        new Dictionary<string, string> { ["tvdb"] = "1" + index, ["tmdb"] = "2" + index, ["imdb"] = "tt" + index })).ToArray();
    var trimmed = await batchService.GetAndroidTvDiscoveryAsync("0123456789abcdef0123456789abcdef", manySeeds, CancellationToken.None);
    Assert.True(trimmed.IsSuccess, trimmed.Failure?.Message);
    using var trimmedBatch = JsonDocument.Parse(batchHandler.Requests[0].Content!);
    Assert.Equal(8, trimmedBatch.RootElement.GetArrayLength());
    Assert.Equal("tvdb", trimmedBatch.RootElement[0].GetProperty("variables").GetProperty("source").GetString());
    Assert.Equal(20, trimmedBatch.RootElement[0].GetProperty("variables").GetProperty("values").GetArrayLength());
    Assert.Equal("10", trimmedBatch.RootElement[0].GetProperty("variables").GetProperty("values")[0].GetString());
    Assert.Equal("119", trimmedBatch.RootElement[0].GetProperty("variables").GetProperty("values")[19].GetString());
    Assert.Equal(ScryerAndroidTvLimits.RecommendationSeeds, 20);

    // Two seeds whose ids come back in one operation are matched to their own titles by external
    // id, in seed order, and a title backs only one rail even when two seeds resolve to it.
    var sharedHandler = new RecordingHandler(request =>
    {
        var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
        if (body.TrimStart().StartsWith('['))
        {
            using var operations = JsonDocument.Parse(body);
            var count = operations.RootElement.GetArrayLength();
            var first = """{"data":{"titlesByExternalIds":[{"id":"t-b","name":"B","facet":"MOVIE","externalIds":[{"source":"tmdb","value":"2"}],"moreLikeThis":[{"id":"b1","targetKey":"tmdb:movie:20","targetKind":"MOVIE","displayTitle":"Like B","year":2020,"posterUrl":null}]},{"id":"t-a","name":"A","facet":"MOVIE","externalIds":[{"source":"tmdb","value":"1"}],"moreLikeThis":[{"id":"a1","targetKey":"tmdb:movie:10","targetKind":"MOVIE","displayTitle":"Like A","year":2021,"posterUrl":null}]}]}}""";
            return JsonResponse("[" + string.Join(",", new[] { first }.Concat(Enumerable.Repeat("""{"data":{"titlesByExternalIds":[]}}""", count - 1))) + "]");
        }

        return JsonResponse("""{"data":{"discoveryHomeCards":{"canViewPersonalized":false,"heroItem":null,"publicSections":[],"personalizedSections":[]}}}""");
    });
    var sharedService = new ScryerGraphqlService(new FixedConfigurationProvider(ValidOAuthConfiguration()), new TokenSession(), sharedHandler);
    var shared = await sharedService.GetAndroidTvDiscoveryAsync("0123456789abcdef0123456789abcdef", new[]
    {
        new ScryerRecommendationSeed("A", "MOVIE", new Dictionary<string, string> { ["Tmdb"] = "1" }),
        new ScryerRecommendationSeed("B", "MOVIE", new Dictionary<string, string> { ["tmdb"] = "2" }),
        new ScryerRecommendationSeed("A again", "MOVIE", new Dictionary<string, string> { ["tmdb"] = "1" }),
    }, CancellationToken.None);
    Assert.True(shared.IsSuccess, shared.Failure?.Message);
    Assert.True(shared.Value!.Select(rail => rail.Title).SequenceEqual(new[] { "More like A", "More like B" }));
    Assert.Equal("tmdb:movie:10", shared.Value![0].Items[0].TargetKey);
    Assert.Equal("tmdb:movie:20", shared.Value![1].Items[0].TargetKey);

    // Scryer answers an over-quota batch with HTTP 200 and a single error object instead of an
    // array. That is a rate limit, not an unreadable response, and it is reported as one so the
    // channel retries later instead of blaming the payload.
    var limitedHandler = new RecordingHandler(_ => JsonResponse("""{"errors":[{"message":"rate limited","extensions":{"code":"RATE_LIMITED","retryAfterSeconds":30}}]}"""));
    var limitedService = new ScryerGraphqlService(new FixedConfigurationProvider(ValidOAuthConfiguration()), new TokenSession(), limitedHandler);
    var limited = await limitedService.GetAndroidTvDiscoveryAsync("0123456789abcdef0123456789abcdef", seeds, CancellationToken.None);
    Assert.False(limited.IsSuccess);
    Assert.Equal(ScryerFailureCode.RateLimited, limited.Failure!.Code);

    // One odd row in Scryer's data must not blank the channel: an item without a title is left
    // out, an unreadable year or poster is dropped from an otherwise good item, an unreadable
    // section is skipped, and only a missing section list is a failure that names itself.
    var oddResponses = new Queue<string>(new[]
    {
        """[{"data":{"titlesByExternalIds":[]}},{"data":{"titlesByExternalIds":[]}}]""",
        """{"data":{"discoveryHomeCards":{"canViewPersonalized":false,"heroItem":null,"publicSections":[{"sectionId":"odd","title":"Odd","items":[{"id":"no-title","targetKey":"tmdb:movie:1","targetKind":"MOVIE","displayTitle":"","year":2020,"posterUrl":null},{"id":"kept","targetKey":"tmdb:movie:2","targetKind":"MOVIE","displayTitle":"Kept","year":0,"posterUrl":""},{"id":"person","targetKey":"tmdb:person:3","targetKind":"PERSON","displayTitle":"Someone","year":null,"posterUrl":null}]},{"sectionId":"broken","title":"Broken","items":"nope"},{"sectionId":"fine","title":"Fine","items":[{"id":"four","targetKey":"tvdb:series:4","targetKind":"SERIES","displayTitle":"Fourth","year":2019,"posterUrl":"ftp://bad/poster"}]}],"personalizedSections":[]}}}"""
    });
    var oddHandler = new RecordingHandler(_ => JsonResponse(oddResponses.Dequeue()));
    var oddService = new ScryerGraphqlService(new FixedConfigurationProvider(ValidOAuthConfiguration()), new TokenSession(), oddHandler);
    var odd = await oddService.GetAndroidTvDiscoveryAsync("0123456789abcdef0123456789abcdef", seeds, CancellationToken.None);
    Assert.True(odd.IsSuccess, odd.Failure?.Message);
    Assert.True(odd.Value!.Select(rail => rail.Title).SequenceEqual(new[] { "Odd", "Fine" }));
    Assert.Equal(1, odd.Value![0].Items.Count);
    Assert.Equal("Kept", odd.Value![0].Items[0].DisplayTitle);
    Assert.Equal(null, odd.Value![0].Items[0].Year);
    Assert.Equal(null, odd.Value![0].Items[0].PosterUrl);
    Assert.Equal(null, odd.Value![1].Items[0].PosterUrl);

    var missingResponses = new Queue<string>(new[]
    {
        """[{"data":{"titlesByExternalIds":[]}},{"data":{"titlesByExternalIds":[]}}]""",
        """{"data":{"discoveryHomeCards":{"canViewPersonalized":false,"heroItem":null,"personalizedSections":[]}}}"""
    });
    var missingHandler = new RecordingHandler(_ => JsonResponse(missingResponses.Dequeue()));
    var missingService = new ScryerGraphqlService(new FixedConfigurationProvider(ValidOAuthConfiguration()), new TokenSession(), missingHandler);
    var missing = await missingService.GetAndroidTvDiscoveryAsync("0123456789abcdef0123456789abcdef", seeds, CancellationToken.None);
    Assert.False(missing.IsSuccess);
    Assert.Equal(ScryerFailureCode.InvalidResponse, missing.Failure!.Code);
    Assert.Contains("publicSections", missing.Failure.Message);
}

static async Task AndroidTvActionsAsync()
{
    const string userId = "0123456789abcdef0123456789abcdef";
    var manageResponses = new Queue<string>(new[]
    {
        """{"data":{"discoveryItemDetail":{"targetKey":"tmdb:movie:42","targetKind":"MOVIE","displayTitle":"Answer","year":2026,"posterUrl":null,"overview":"Overview","rating":null,"ratingSources":[],"externalRatings":[],"externalIds":[{"source":"tmdb","id":"42"}]}}}""",
        """{"data":{"libraries":[{"id":"movies","facet":"MOVIE","name":"Movies","slug":"movies","isDefault":true,"qualityProfileId":"profile-hd","roots":[]}]}}""",
        """{"data":{"addTitle":{"title":{"id":"title","name":"Answer","libraryId":"movies","facet":"MOVIE","monitored":true},"metadataHydrationState":"READY","reusedExistingTitle":false}}}"""
    });
    var manageHandler = new RecordingHandler(_ => JsonResponse(manageResponses.Dequeue()));
    var manageService = new ScryerGraphqlService(new FixedConfigurationProvider(ValidOAuthConfiguration()), new TokenSession(), manageHandler);
    var managed = await manageService.ResolveDefaultTvActionAndExecuteAsync(userId, "tmdb:movie:42", "MOVIE", null, CancellationToken.None);
    Assert.True(managed.IsSuccess, managed.Failure?.Message);
    Assert.Equal(ScryerTvActionKind.Added, managed.Value!.Kind);
    Assert.Equal("Movies", managed.Value.LibraryName);
    using (var addRequest = JsonDocument.Parse(manageHandler.Requests[2].Content!))
    {
        var input = addRequest.RootElement.GetProperty("variables").GetProperty("input");
        Assert.Equal("Answer", input.GetProperty("name").GetString());
        Assert.True(input.GetProperty("monitored").GetBoolean());
        Assert.Equal("MONITORED", input.GetProperty("options").GetProperty("monitorType").GetString());
        Assert.Equal("profile-hd", input.GetProperty("options").GetProperty("qualityProfileId").GetString());
    }

    var requestResponses = new Queue<string>(new[]
    {
        // Scryer's real detail payload: a lowercase target kind, more external ids than any client
        // needs (one of them unreadable, one repeated), a year it does not know, and a long overview.
        """{"data":{"discoveryItemDetail":{"targetKey":"tvdb:series:7","targetKind":"series","displayTitle":"Seven","year":0,"posterUrl":null,"overview":"xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx","rating":null,"ratingSources":[],"externalRatings":[],"externalIds":[{"source":"tvdb","kind":"series","id":"7"},{"source":"TVDB","kind":"series","id":"7"},{"source":"imdb","kind":"series","id":""},{"source":"source0","kind":"series","id":"0"},{"source":"source1","kind":"series","id":"1"},{"source":"source2","kind":"series","id":"2"},{"source":"source3","kind":"series","id":"3"},{"source":"source4","kind":"series","id":"4"},{"source":"source5","kind":"series","id":"5"},{"source":"source6","kind":"series","id":"6"},{"source":"source7","kind":"series","id":"7"},{"source":"source8","kind":"series","id":"8"},{"source":"source9","kind":"series","id":"9"},{"source":"source10","kind":"series","id":"10"},{"source":"source11","kind":"series","id":"11"},{"source":"source12","kind":"series","id":"12"},{"source":"source13","kind":"series","id":"13"},{"source":"source14","kind":"series","id":"14"},{"source":"source15","kind":"series","id":"15"},{"source":"source16","kind":"series","id":"16"},{"source":"source17","kind":"series","id":"17"}],"canonicalTags":[]}}}""",
        """{"data":{"libraries":[]}}""",
        """{"data":{"libraries":[{"id":"shows","facet":"SERIES","name":"Shows","slug":"shows","isDefault":true,"requestQualityProfileIds":["profile-tv"],"requestQualityProfileDefaultId":"profile-tv","roots":[]}]}}""",
        """{"data":{"submitMediaRequest":{"requestId":"request-1"}}}"""
    });
    var requestHandler = new RecordingHandler(_ => JsonResponse(requestResponses.Dequeue()));
    var requestService = new ScryerGraphqlService(new FixedConfigurationProvider(ValidOAuthConfiguration()), new TokenSession(), requestHandler);
    var requested = await requestService.ResolveDefaultTvActionAndExecuteAsync(userId, "tvdb:series:7", "SERIES", null, CancellationToken.None);
    Assert.True(requested.IsSuccess, requested.Failure?.Message);
    Assert.Equal(ScryerTvActionKind.Requested, requested.Value!.Kind);
    using (var request = JsonDocument.Parse(requestHandler.Requests[3].Content!))
    {
        var input = request.RootElement.GetProperty("variables").GetProperty("input");
        Assert.Equal("MONITORED", input.GetProperty("requestedMonitorType").GetString());
        Assert.Equal("profile-tv", input.GetProperty("requestedQualityProfileId").GetString());
        // Nineteen readable, distinct ids survive; the empty one and the repeat do not.
        Assert.Equal(19, input.GetProperty("externalIds").GetArrayLength());
        Assert.Equal("tvdb", input.GetProperty("externalIds")[0].GetProperty("source").GetString());
        Assert.Equal("7", input.GetProperty("externalIds")[0].GetProperty("value").GetString());
        Assert.Equal(JsonValueKind.Null, input.GetProperty("year").ValueKind);
        Assert.Equal(8192, input.GetProperty("overview").GetString()!.Length);
    }

    var ambiguousResponses = new Queue<string>(new[]
    {
        """{"data":{"discoveryItemDetail":{"targetKey":"tmdb:movie:42","targetKind":"MOVIE","displayTitle":"Answer","year":2026,"posterUrl":null,"overview":null,"rating":null,"ratingSources":[],"externalRatings":[],"externalIds":[{"source":"tmdb","id":"42"}]}}}""",
        """{"data":{"libraries":[{"id":"one","facet":"MOVIE","name":"One","slug":"one","isDefault":true,"qualityProfileId":"p1","roots":[]},{"id":"two","facet":"MOVIE","name":"Two","slug":"two","isDefault":true,"qualityProfileId":"p2","roots":[]}]}}"""
    });
    var ambiguousHandler = new RecordingHandler(_ => JsonResponse(ambiguousResponses.Dequeue()));
    var ambiguousService = new ScryerGraphqlService(new FixedConfigurationProvider(ValidOAuthConfiguration()), new TokenSession(), ambiguousHandler);
    var ambiguous = await ambiguousService.ResolveDefaultTvActionAndExecuteAsync(userId, "tmdb:movie:42", "MOVIE", null, CancellationToken.None);
    Assert.False(ambiguous.IsSuccess);
    Assert.Equal("Configure exactly one default Scryer library for this media type.", ambiguous.Failure!.Message);
    Assert.Equal(2, ambiguousHandler.Requests.Count);

    // A recommendation row names an anime as a series (targetKind "series"); the detail's content
    // type says anime, and that decides the library, not the row.
    var animeResponses = new Queue<string>(new[]
    {
        """{"data":{"discoveryItemDetail":{"targetKey":"tvdb:series:299497","targetKind":"series","contentType":"anime","displayTitle":"Orphans","year":2015,"posterUrl":null,"overview":"Mars.","rating":null,"ratingSources":[],"externalRatings":[],"externalIds":[{"source":"tvdb","kind":"series","id":"299497"},{"source":"anidb","kind":"anime","id":"11372"}]}}}""",
        """{"data":{"libraries":[{"id":"anime_default_library","facet":"ANIME","name":"Anime","slug":"anime","isDefault":true,"qualityProfileId":"wizard-anime","roots":[]}]}}""",
        """{"data":{"addTitle":{"title":{"id":"title","name":"Orphans","libraryId":"anime_default_library","facet":"ANIME","monitored":true},"metadataHydrationState":"READY","reusedExistingTitle":false}}}"""
    });
    var animeHandler = new RecordingHandler(_ => JsonResponse(animeResponses.Dequeue()));
    var animeService = new ScryerGraphqlService(new FixedConfigurationProvider(ValidOAuthConfiguration()), new TokenSession(), animeHandler);
    var anime = await animeService.ResolveDefaultTvActionAndExecuteAsync(userId, "tvdb:series:299497", "SERIES", null, CancellationToken.None);
    Assert.True(anime.IsSuccess, anime.Failure?.Message);
    Assert.Equal("Anime", anime.Value!.LibraryName);
    using (var libraries = JsonDocument.Parse(animeHandler.Requests[1].Content!))
    {
        Assert.Equal("ANIME", libraries.RootElement.GetProperty("variables").GetProperty("facet").GetString());
    }

    using (var add = JsonDocument.Parse(animeHandler.Requests[2].Content!))
    {
        var input = add.RootElement.GetProperty("variables").GetProperty("input");
        Assert.Equal("ANIME", input.GetProperty("facet").GetString());
        Assert.Equal("anime_default_library", input.GetProperty("libraryId").GetString());
    }

    // Scryer's discovery store has no detail for a title that only the title graph knows
    // (discoveryItemDetail is null). The row's own name, year and stored ids carry the add, and the
    // key itself contributes its id even when nothing was stored.
    var fallbackResponses = new Queue<string>(new[]
    {
        """{"data":{"discoveryItemDetail":null}}""",
        """{"data":{"libraries":[{"id":"anime_default_library","facet":"ANIME","name":"Anime","slug":"anime","isDefault":true,"qualityProfileId":"wizard-anime","roots":[]}]}}""",
        """{"data":{"addTitle":{"title":{"id":"title","name":"Azur Lane","libraryId":"anime_default_library","facet":"ANIME","monitored":true},"metadataHydrationState":"READY","reusedExistingTitle":true}}}"""
    });
    var fallbackHandler = new RecordingHandler(_ => JsonResponse(fallbackResponses.Dequeue()));
    var fallbackService = new ScryerGraphqlService(new FixedConfigurationProvider(ValidOAuthConfiguration()), new TokenSession(), fallbackHandler);
    var fallback = new ScryerTvActionFallback("Azur Lane", 2019, "Ships.", new[] { new ScryerTvExternalId("TMDB", "90290"), new ScryerTvExternalId("tvdb", "367277") });
    var fellBack = await fallbackService.ResolveDefaultTvActionAndExecuteAsync(userId, "tvdb:series:367277", "ANIME", fallback, CancellationToken.None);
    Assert.True(fellBack.IsSuccess, fellBack.Failure?.Message);
    Assert.Equal(ScryerTvActionKind.AlreadyPresent, fellBack.Value!.Kind);
    using (var add = JsonDocument.Parse(fallbackHandler.Requests[2].Content!))
    {
        var input = add.RootElement.GetProperty("variables").GetProperty("input");
        Assert.Equal("Azur Lane", input.GetProperty("name").GetString());
        Assert.Equal(2019, input.GetProperty("year").GetInt32());
        Assert.Equal(2, input.GetProperty("externalIds").GetArrayLength());
        Assert.Equal("tmdb", input.GetProperty("externalIds")[0].GetProperty("source").GetString());
        Assert.Equal("tvdb", input.GetProperty("externalIds")[1].GetProperty("source").GetString());
    }

    var keyOnlyResponses = new Queue<string>(new[]
    {
        """{"data":{"discoveryItemDetail":null}}""",
        """{"data":{"libraries":[{"id":"anime_default_library","facet":"ANIME","name":"Anime","slug":"anime","isDefault":true,"qualityProfileId":"wizard-anime","roots":[]}]}}""",
        """{"data":{"addTitle":{"title":{"id":"title","name":"Azur Lane","libraryId":"anime_default_library","facet":"ANIME","monitored":true},"metadataHydrationState":"READY","reusedExistingTitle":false}}}"""
    });
    var keyOnlyHandler = new RecordingHandler(_ => JsonResponse(keyOnlyResponses.Dequeue()));
    var keyOnlyService = new ScryerGraphqlService(new FixedConfigurationProvider(ValidOAuthConfiguration()), new TokenSession(), keyOnlyHandler);
    var keyOnly = await keyOnlyService.ResolveDefaultTvActionAndExecuteAsync(userId, "tvdb:series:367277", "ANIME", new ScryerTvActionFallback("Azur Lane", null, null, Array.Empty<ScryerTvExternalId>()), CancellationToken.None);
    Assert.True(keyOnly.IsSuccess, keyOnly.Failure?.Message);
    using (var add = JsonDocument.Parse(keyOnlyHandler.Requests[2].Content!))
    {
        var ids = add.RootElement.GetProperty("variables").GetProperty("input").GetProperty("externalIds");
        Assert.Equal(1, ids.GetArrayLength());
        Assert.Equal("tvdb", ids[0].GetProperty("source").GetString());
        Assert.Equal("367277", ids[0].GetProperty("value").GetString());
    }

    // Without a row to fall back on, a null detail is reported as the item being gone.
    var goneHandler = new RecordingHandler(_ => JsonResponse("""{"data":{"discoveryItemDetail":null}}"""));
    var goneService = new ScryerGraphqlService(new FixedConfigurationProvider(ValidOAuthConfiguration()), new TokenSession(), goneHandler);
    var gone = await goneService.ResolveDefaultTvActionAndExecuteAsync(userId, "tvdb:series:367277", "ANIME", null, CancellationToken.None);
    Assert.False(gone.IsSuccess);
    Assert.Equal("This discovery item is no longer valid.", gone.Failure!.Message);

    // Stored ids round-trip through the row's provider id and skip anything that would not.
    var encoded = ScryerDiscoveryChannel.EncodeExternalIds(new[] { new ScryerTvExternalId("TVDB", "367277"), new ScryerTvExternalId("bad;source", "1"), new ScryerTvExternalId("imdb", "tt123") });
    Assert.Equal("tvdb=367277;imdb=tt123", encoded);
    var decoded = ScryerDiscoveryChannel.ParseExternalIds(encoded + ";broken;=x;y=");
    Assert.Equal(2, decoded.Count);
    Assert.Equal("imdb", decoded[1].Source);
    Assert.Equal("tt123", decoded[1].Value);
}

static async Task AndroidTvChannelAsync()
{
    const string userId = "0123456789abcdef0123456789abcdef";
    var jellyfinUser = new User("tv-user", "test-auth", "test-reset") { Id = Guid.ParseExact(userId, "N") };
    var handler = new RecordingHandler(_ => JsonResponse("""{"data":{"discoveryHomeCards":{"canViewPersonalized":true,"heroItem":null,"publicSections":[],"personalizedSections":[{"sectionId":"personal","title":"For You","items":[{"id":"one","targetKey":"tmdb:movie:1","targetKind":"MOVIE","displayTitle":"First","year":2026,"posterUrl":"https://scryer.example.test/first.avif"}]}]}}}"""));
    var graphql = new ScryerGraphqlService(new FixedConfigurationProvider(ValidOAuthConfiguration()), new TokenSession(), handler);
    var time = new ManualTimeProvider(new DateTimeOffset(2026, 9, 2, 12, 15, 0, TimeSpan.Zero));
    var libraryManager = LibraryManagerHarness.Create().Contract;
    var userManager = UserManagerHarness.Create(jellyfinUser).Contract;
    var enabled = TvConfiguration(androidTvChannel: true);
    var hasStoredGrant = false;
    var channel = new ScryerDiscoveryChannel(new TokenSession(), graphql, libraryManager, userManager, time, () => enabled, _ => hasStoredGrant);
    var query = new InternalChannelItemQuery { UserId = jellyfinUser.Id };

    var cacheKey = channel.GetCacheKey(userId);
    time.Advance(TimeSpan.FromHours(6));
    Assert.Equal(cacheKey, channel.GetCacheKey(userId));
    time.Advance(TimeSpan.FromHours(24));
    Assert.False(string.Equals(cacheKey, channel.GetCacheKey(userId), StringComparison.Ordinal));
    // Connecting must change the key. Jellyfin retires a channel row only when it actually
    // re-queries the channel, so without this a "Connect Scryer" stub published while the user was
    // disconnected keeps being served after they connect.
    var disconnectedKey = channel.GetCacheKey(userId);
    hasStoredGrant = true;
    Assert.False(string.Equals(disconnectedKey, channel.GetCacheKey(userId), StringComparison.Ordinal));
    hasStoredGrant = false;
    Assert.Equal(disconnectedKey, channel.GetCacheKey(userId));
    Assert.False(string.Equals(
        ScryerDiscoveryChannel.StableId(userId, "title", "tmdb:movie:1"),
        ScryerDiscoveryChannel.StableId("11111111111111111111111111111111", "title", "tmdb:movie:1"),
        StringComparison.Ordinal));
    // Jellyfin writes ProviderIds only when it creates the row, so a title's row id has to change
    // whenever the kind or the stored external ids change; otherwise a title first seen as SERIES
    // (Azur Lane, before Scryer's content type was read) keeps acting as SERIES forever.
    var seriesRowId = ScryerDiscoveryChannel.TitleItemId(userId, "tvdb:series:367277", "SERIES", "");
    Assert.False(string.Equals(
        seriesRowId,
        ScryerDiscoveryChannel.TitleItemId(userId, "tvdb:series:367277", "ANIME", ""),
        StringComparison.Ordinal));
    Assert.False(string.Equals(
        seriesRowId,
        ScryerDiscoveryChannel.TitleItemId(userId, "tvdb:series:367277", "SERIES", "tvdb=367277"),
        StringComparison.Ordinal));
    Assert.Equal(seriesRowId, ScryerDiscoveryChannel.TitleItemId(userId, "tvdb:series:367277", "SERIES", ""));

    Assert.True(channel.IsEnabledFor(userId));
    Assert.Equal(2, channel.GetChannelFeatures().AutoRefreshLevels);

    var root = await channel.GetChannelItems(query, CancellationToken.None);
    Assert.Equal(1, root.TotalRecordCount);
    Assert.Equal(ChannelItemType.Folder, root.Items[0].Type);
    Assert.Equal(ChannelFolderType.Container, root.Items[0].FolderType);
    query.FolderId = root.Items[0].Id;
    var titles = await channel.GetChannelItems(query, CancellationToken.None);
    Assert.Equal(1, titles.TotalRecordCount);
    var title = titles.Items[0];
    Assert.Equal(ChannelItemType.Folder, title.Type);
    // Never Series: Jellyfin would persist it as a real Series row and refresh TVDB/TMDB on it.
    Assert.Equal(ChannelFolderType.Container, title.FolderType);
    Assert.Equal("tmdb:movie:1", title.ProviderIds[ScryerDiscoveryChannel.TargetProviderId]);
    Assert.Equal("MOVIE", title.ProviderIds[ScryerDiscoveryChannel.KindProviderId]);
    title.ProviderIds.TryGetValue(ScryerDiscoveryChannel.ExternalIdsProviderId, out var publishedIds);
    Assert.Equal(ScryerDiscoveryChannel.TitleItemId(userId, "tmdb:movie:1", "MOVIE", publishedIds ?? string.Empty), title.Id);
    // AVIF posters pass through unchanged: Jellyfin caches the file and serves the original bytes
    // when Skia cannot transcode them, and the Android TV 12+ client decodes AVIF itself.
    Assert.Equal("https://scryer.example.test/first.avif", title.ImageUrl);

    var channelImage = await channel.GetChannelImage(ImageType.Primary, CancellationToken.None);
    Assert.True(channelImage.HasImage);
    Assert.Equal(ImageFormat.Png, channelImage.Format);
    Assert.True(channelImage.Stream is not null);
    channelImage.Stream?.Dispose();

    var services = new ServiceCollection();
    new PluginServiceRegistrator().RegisterServices(services, InterfaceProxy.Create<IServerApplicationHost>());
    Assert.True(services.Any(descriptor => descriptor.ServiceType == typeof(IChannel)));

    // The daily Refresh Channels task uses Guid.Empty; it must never persist stub rows.
    var anonymous = await channel.GetChannelItems(new InternalChannelItemQuery { UserId = Guid.Empty }, CancellationToken.None);
    Assert.Equal(0, anonymous.TotalRecordCount);
    Assert.Equal(0, anonymous.Items.Count);

    var unknown = await channel.GetChannelItems(
        new InternalChannelItemQuery { UserId = Guid.ParseExact("11111111111111111111111111111111", "N") },
        CancellationToken.None);
    Assert.Equal(0, unknown.Items.Count);

    var unlinked = new ScryerDiscoveryChannel(new UnlinkedSession(), graphql, libraryManager, userManager, time, () => enabled);
    var instruction = await unlinked.GetChannelItems(new InternalChannelItemQuery { UserId = jellyfinUser.Id }, CancellationToken.None);
    Assert.Equal("Connect Scryer in Jellyfin Web", instruction.Items.Single().Name);
    Assert.Equal(0, instruction.Items.Single().ProviderIds.Count);
    Assert.Equal(ChannelFolderType.Container, instruction.Items.Single().FolderType);
}

static async Task AndroidTvChannelLogsGuidanceAsync()
{
    const string userId = "0123456789abcdef0123456789abcdef";
    var jellyfinUser = new User("tv-user", "test-auth", "test-reset") { Id = Guid.ParseExact(userId, "N") };
    var time = new ManualTimeProvider(new DateTimeOffset(2026, 9, 2, 12, 15, 0, TimeSpan.Zero));
    var libraryManager = LibraryManagerHarness.Create().Contract;
    var userManager = UserManagerHarness.Create(jellyfinUser).Contract;
    var enabled = TvConfiguration(androidTvChannel: true);
    var query = new InternalChannelItemQuery { UserId = jellyfinUser.Id };

    // A card on a television is not a diagnosis. When Scryer cannot answer, the plugin publishes
    // "Scryer Discovery unavailable"; without a log line an administrator has nothing to act on.
    var offline = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
    {
        Content = new StringContent("upstream down", Encoding.UTF8, "text/plain")
    });
    var failingGraphql = new ScryerGraphqlService(new FixedConfigurationProvider(ValidOAuthConfiguration()), new TokenSession(), offline);
    var unavailableLog = new RecordingLogger();
    var unavailable = new ScryerDiscoveryChannel(
        new TokenSession(), failingGraphql, libraryManager, userManager, time, () => enabled, _ => true, unavailableLog);

    var unavailableItems = await unavailable.GetChannelItems(query, CancellationToken.None);
    Assert.Equal("Scryer Discovery unavailable", unavailableItems.Items.Single().Name);
    var warning = unavailableLog.Entries.Single(entry => entry.Level == LogLevel.Warning);
    Assert.True(warning.Message.Contains("unavailable", StringComparison.Ordinal), "the warning names the published card");
    Assert.True(warning.Message.Contains("scryer_offline", StringComparison.Ordinal), "the warning carries the Scryer failure code");

    // A user who has simply never linked is an ordinary state. Logging that at warning level
    // would train an administrator to ignore the level that carries real faults.
    var healthy = new RecordingHandler(_ => JsonResponse("""{"data":{"discoveryHomeCards":{"canViewPersonalized":true,"heroItem":null,"publicSections":[],"personalizedSections":[]}}}"""));
    var graphql = new ScryerGraphqlService(new FixedConfigurationProvider(ValidOAuthConfiguration()), new TokenSession(), healthy);
    var connectLog = new RecordingLogger();
    var unlinked = new ScryerDiscoveryChannel(
        new UnlinkedSession(), graphql, libraryManager, userManager, time, () => enabled, _ => false, connectLog);

    var connectItems = await unlinked.GetChannelItems(query, CancellationToken.None);
    Assert.Equal("Connect Scryer in Jellyfin Web", connectItems.Items.Single().Name);
    Assert.Equal(0, connectLog.Entries.Count(entry => entry.Level == LogLevel.Warning));
    Assert.Equal(1, connectLog.Entries.Count(entry => entry.Level == LogLevel.Debug));
}

static async Task AndroidTvChannelGuidanceIsRootOnlyAsync()
{
    const string userId = "0123456789abcdef0123456789abcdef";
    var jellyfinUser = new User("tv-user", "test-auth", "test-reset") { Id = Guid.ParseExact(userId, "N") };
    var time = new ManualTimeProvider(new DateTimeOffset(2026, 9, 2, 12, 15, 0, TimeSpan.Zero));
    var libraryManager = LibraryManagerHarness.Create().Contract;
    var userManager = UserManagerHarness.Create(jellyfinUser).Contract;
    var enabled = TvConfiguration(androidTvChannel: true);
    var root = new InternalChannelItemQuery { UserId = jellyfinUser.Id };

    // Jellyfin 10.11.11 crashed twice on the production server when a user opened a guidance
    // card: the channel answered the card's own folder query with the card again, Jellyfin
    // persisted the row with its own id as ParentId, and BaseItem.OfficialRatingForComparison
    // recursed through that parent chain until the process died of a stack overflow.
    var offline = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
    {
        Content = new StringContent("upstream down", Encoding.UTF8, "text/plain")
    });
    var failingGraphql = new ScryerGraphqlService(new FixedConfigurationProvider(ValidOAuthConfiguration()), new TokenSession(), offline);
    var unavailable = new ScryerDiscoveryChannel(new TokenSession(), failingGraphql, libraryManager, userManager, time, () => enabled, _ => true);

    var beforeGuidance = unavailable.GetCacheKey(userId);
    var card = (await unavailable.GetChannelItems(root, CancellationToken.None)).Items.Single();
    Assert.Equal("Scryer Discovery unavailable", card.Name);
    var inside = await unavailable.GetChannelItems(new InternalChannelItemQuery { UserId = jellyfinUser.Id, FolderId = card.Id }, CancellationToken.None);
    Assert.Equal(0, inside.Items.Count);
    Assert.Equal(0, inside.TotalRecordCount);
    // Nor does an unavailable Scryer put a card under a rail folder left over from a good response.
    var underRail = await unavailable.GetChannelItems(new InternalChannelItemQuery { UserId = jellyfinUser.Id, FolderId = "scryer-rail-0000" }, CancellationToken.None);
    Assert.Equal(0, underRail.Items.Count);

    // A guidance card is transient, so Jellyfin's three-hour response cache must not pin it: the
    // key rolls every retry interval while a card is the latest thing published for this user.
    var afterGuidance = unavailable.GetCacheKey(userId);
    Assert.False(string.Equals(beforeGuidance, afterGuidance, StringComparison.Ordinal));
    Assert.Equal(afterGuidance, unavailable.GetCacheKey(userId));
    time.Advance(ScryerDiscoveryChannel.GuidanceRetryInterval);
    Assert.False(string.Equals(afterGuidance, unavailable.GetCacheKey(userId), StringComparison.Ordinal));
    // Other users are unaffected.
    Assert.False(unavailable.GetCacheKey("11111111111111111111111111111111").Contains(":retry", StringComparison.Ordinal));

    // The connect card behaves the same way.
    var healthy = new RecordingHandler(_ => JsonResponse("""{"data":{"discoveryHomeCards":{"canViewPersonalized":true,"heroItem":null,"publicSections":[],"personalizedSections":[{"sectionId":"personal","title":"For You","items":[{"id":"one","targetKey":"tmdb:movie:1","targetKind":"MOVIE","displayTitle":"First","year":2026,"posterUrl":null}]}]}}}"""));
    var graphql = new ScryerGraphqlService(new FixedConfigurationProvider(ValidOAuthConfiguration()), new TokenSession(), healthy);
    var unlinked = new ScryerDiscoveryChannel(new UnlinkedSession(), graphql, libraryManager, userManager, time, () => enabled, _ => false);
    var connect = (await unlinked.GetChannelItems(root, CancellationToken.None)).Items.Single();
    Assert.Equal("Connect Scryer in Jellyfin Web", connect.Name);
    Assert.Equal(0, (await unlinked.GetChannelItems(new InternalChannelItemQuery { UserId = jellyfinUser.Id, FolderId = connect.Id }, CancellationToken.None)).Items.Count);
    Assert.True(unlinked.GetCacheKey(userId).Contains(":retry", StringComparison.Ordinal));

    // Once real rails are published the key settles back to the daily one and stays put.
    var linked = new ScryerDiscoveryChannel(new TokenSession(), graphql, libraryManager, userManager, time, () => enabled, _ => true);
    Assert.Equal(1, (await linked.GetChannelItems(root, CancellationToken.None)).Items.Count);
    var settled = linked.GetCacheKey(userId);
    Assert.False(settled.Contains(":retry", StringComparison.Ordinal));
    time.Advance(ScryerDiscoveryChannel.GuidanceRetryInterval * 3);
    Assert.Equal(settled, linked.GetCacheKey(userId));

    // Defence in depth: nothing is ever listed as a child of itself, whatever produced it.
    var rails = new[]
    {
        new ScryerTvDiscoveryRail("r", "Rail", new[] { new ScryerTvDiscoveryItem("tmdb:movie:1", "MOVIE", "First", 2026, null, null) })
    };
    var published = ScryerDiscoveryChannel.Publish(rails, railCap: 5, itemCap: 5, titleCap: 5);
    Assert.Equal(1, published.Count);
    Assert.Equal(1, published[0].Count);
    Assert.Equal(0, ScryerDiscoveryChannel.Publish(rails, railCap: 5, itemCap: 5, titleCap: 0).Count);
    Assert.Equal(0, ScryerDiscoveryChannel.Publish(rails, railCap: 0, itemCap: 5, titleCap: 5).Count);
}

static async Task AndroidTvChannelLimitsAsync()
{
    const string userId = "0123456789abcdef0123456789abcdef";
    var jellyfinUser = new User("tv-user", "test-auth", "test-reset") { Id = Guid.ParseExact(userId, "N") };

    // Four sections of five titles. Scryer's discovery query takes no size arguments, so a real
    // server can answer with far more than this and every published row lands in Jellyfin's own
    // library database, once per user.
    var sections = string.Join(",", Enumerable.Range(0, 4).Select(section =>
        "{\"sectionId\":\"s" + section + "\",\"title\":\"Section " + section + "\",\"items\":[" +
        string.Join(",", Enumerable.Range(0, 5).Select(item =>
            "{\"id\":\"i" + section + "x" + item + "\",\"targetKey\":\"tmdb:movie:" + section + item +
            "\",\"targetKind\":\"MOVIE\",\"displayTitle\":\"Title " + section + item +
            "\",\"year\":2026,\"posterUrl\":null}")) +
        "]}"));
    var body = "{\"data\":{\"discoveryHomeCards\":{\"canViewPersonalized\":true,\"heroItem\":null," +
        "\"publicSections\":[],\"personalizedSections\":[" + sections + "]}}}";

    var time = new ManualTimeProvider(new DateTimeOffset(2026, 9, 2, 12, 15, 0, TimeSpan.Zero));
    var libraryManager = LibraryManagerHarness.Create().Contract;
    var userManager = UserManagerHarness.Create(jellyfinUser).Contract;
    var query = new InternalChannelItemQuery { UserId = jellyfinUser.Id };

    ScryerDiscoveryChannel Channel(PluginConfiguration configuration)
    {
        var handler = new RecordingHandler(_ => JsonResponse(body));
        var graphql = new ScryerGraphqlService(new FixedConfigurationProvider(ValidOAuthConfiguration()), new TokenSession(), handler);
        return new ScryerDiscoveryChannel(new TokenSession(), graphql, libraryManager, userManager, time, () => configuration, _ => true);
    }

    // An unset limit falls back to the shipped default, which is wide enough for this response.
    var defaults = TvConfiguration(androidTvChannel: true);
    Assert.Equal(40, ScryerAndroidTvLimits.RailCap(defaults));
    Assert.Equal(20, ScryerAndroidTvLimits.ItemsPerRailCap(defaults));
    Assert.Equal(200, ScryerAndroidTvLimits.TitleCap(defaults));
    var everything = await Channel(defaults).GetChannelItems(query, CancellationToken.None);
    Assert.Equal(4, everything.Items.Count);
    var thirdRailId = everything.Items[2].Id;
    var fourthRailId = everything.Items[3].Id;

    // A nonsensical value falls back rather than publishing nothing, and an oversized one is capped.
    var nonsense = TvConfiguration(androidTvChannel: true);
    nonsense.MaxAndroidTvRails = 0;
    nonsense.MaxAndroidTvItemsPerRail = -3;
    nonsense.MaxAndroidTvTitles = 0;
    Assert.Equal(40, ScryerAndroidTvLimits.RailCap(nonsense));
    Assert.Equal(20, ScryerAndroidTvLimits.ItemsPerRailCap(nonsense));
    Assert.Equal(200, ScryerAndroidTvLimits.TitleCap(nonsense));
    var oversized = TvConfiguration(androidTvChannel: true);
    oversized.MaxAndroidTvRails = 999;
    oversized.MaxAndroidTvItemsPerRail = 999;
    oversized.MaxAndroidTvTitles = 99_999;
    Assert.Equal(ScryerAndroidTvLimits.MaximumRails, ScryerAndroidTvLimits.RailCap(oversized));
    Assert.Equal(ScryerAndroidTvLimits.MaximumItemsPerRail, ScryerAndroidTvLimits.ItemsPerRailCap(oversized));
    Assert.Equal(ScryerAndroidTvLimits.MaximumTitles, ScryerAndroidTvLimits.TitleCap(oversized));

    // The total-title budget governs. Twenty titles offered, twelve allowed: rails are filled in
    // order, the third is cut short, and the fourth is neither listed nor reachable.
    var budgeted = TvConfiguration(androidTvChannel: true);
    budgeted.MaxAndroidTvTitles = 12;
    var budgetedChannel = Channel(budgeted);
    var withinBudget = await budgetedChannel.GetChannelItems(query, CancellationToken.None);
    Assert.Equal(3, withinBudget.Items.Count);
    Assert.False(withinBudget.Items.Any(item => item.Id == fourthRailId));
    var partialRail = await budgetedChannel.GetChannelItems(
        new InternalChannelItemQuery { UserId = jellyfinUser.Id, FolderId = thirdRailId },
        CancellationToken.None);
    Assert.Equal(2, partialRail.Items.Count);
    Assert.Equal(2, partialRail.TotalRecordCount);
    var fullRail = await budgetedChannel.GetChannelItems(
        new InternalChannelItemQuery { UserId = jellyfinUser.Id, FolderId = withinBudget.Items[0].Id },
        CancellationToken.None);
    Assert.Equal(5, fullRail.Items.Count);
    Assert.Equal(0, (await budgetedChannel.GetChannelItems(
        new InternalChannelItemQuery { UserId = jellyfinUser.Id, FolderId = fourthRailId },
        CancellationToken.None)).Items.Count);
    // The rail's etag tracks the published count, so a budget change refreshes it in Jellyfin.
    Assert.False(string.Equals(withinBudget.Items[2].Etag, everything.Items[2].Etag, StringComparison.Ordinal));
    Assert.Equal(withinBudget.Items[0].Etag, everything.Items[0].Etag);

    // Configured limits bound both what the channel publishes and what Jellyfin can store.
    var bounded = TvConfiguration(androidTvChannel: true);
    bounded.MaxAndroidTvRails = 2;
    bounded.MaxAndroidTvItemsPerRail = 3;
    var boundedChannel = Channel(bounded);
    var rails = await boundedChannel.GetChannelItems(query, CancellationToken.None);
    Assert.Equal(2, rails.Items.Count);
    Assert.Equal(2, rails.TotalRecordCount);

    var titles = await boundedChannel.GetChannelItems(
        new InternalChannelItemQuery { UserId = jellyfinUser.Id, FolderId = rails.Items[0].Id },
        CancellationToken.None);
    Assert.Equal(3, titles.Items.Count);
    Assert.Equal(3, titles.TotalRecordCount);

    // A rail the cap excluded is not reachable through a folder id left over from a wider response.
    var excluded = await boundedChannel.GetChannelItems(
        new InternalChannelItemQuery { UserId = jellyfinUser.Id, FolderId = thirdRailId },
        CancellationToken.None);
    Assert.Equal(0, excluded.Items.Count);
}

static async Task AndroidTvChannelDisabledAsync()
{
    const string userId = "0123456789abcdef0123456789abcdef";
    var jellyfinUser = new User("tv-user", "test-auth", "test-reset") { Id = Guid.ParseExact(userId, "N") };
    var handler = new RecordingHandler(_ => throw new InvalidOperationException("A disabled channel must not contact Scryer."));
    var graphql = new ScryerGraphqlService(new FixedConfigurationProvider(ValidOAuthConfiguration()), new TokenSession(), handler);
    var time = new ManualTimeProvider(new DateTimeOffset(2026, 9, 2, 12, 15, 0, TimeSpan.Zero));

    // Jellyfin finds IChannel implementations by type scanning, so the class is always live.
    // Opting out has to be enforced by the instance itself, not by DI registration.
    foreach (var configuration in new[] { TvConfiguration(androidTvChannel: false), null })
    {
        var channel = new ScryerDiscoveryChannel(
            new TokenSession(),
            graphql,
            LibraryManagerHarness.Create().Contract,
            UserManagerHarness.Create(jellyfinUser).Contract,
            time,
            () => configuration);

        Assert.False(channel.IsEnabledFor(userId));
        Assert.Equal(0, channel.GetChannelFeatures().AutoRefreshLevels);

        var forUser = await channel.GetChannelItems(new InternalChannelItemQuery { UserId = jellyfinUser.Id }, CancellationToken.None);
        Assert.Equal(0, forUser.TotalRecordCount);
        Assert.Equal(0, forUser.Items.Count);

        var forTask = await channel.GetChannelItems(new InternalChannelItemQuery { UserId = Guid.Empty }, CancellationToken.None);
        Assert.Equal(0, forTask.TotalRecordCount);
        Assert.Equal(0, forTask.Items.Count);
    }

    // Discovery off must also disable the channel even when the channel flag is on.
    var discoveryOff = TvConfiguration(androidTvChannel: true);
    discoveryOff.EnableDiscovery = false;
    var gated = new ScryerDiscoveryChannel(
        new TokenSession(),
        graphql,
        LibraryManagerHarness.Create().Contract,
        UserManagerHarness.Create(jellyfinUser).Contract,
        time,
        () => discoveryOff);
    Assert.False(gated.IsEnabledFor(userId));
    Assert.Equal(0, (await gated.GetChannelItems(new InternalChannelItemQuery { UserId = jellyfinUser.Id }, CancellationToken.None)).Items.Count);
}

static async Task AndroidTvChannelCleanupAsync()
{
    var channelId = Guid.ParseExact("aaaaaaaabbbbccccddddeeeeeeeeeeee", "N");
    var legacyRail = Guid.ParseExact("11111111111111111111111111111101", "N");
    var legacyStub = Guid.ParseExact("11111111111111111111111111111102", "N");
    var currentRail = Guid.ParseExact("11111111111111111111111111111103", "N");
    var currentTitle = Guid.ParseExact("11111111111111111111111111111104", "N");
    var staleStub = Guid.ParseExact("11111111111111111111111111111107", "N");
    var foreignRow = Guid.ParseExact("11111111111111111111111111111105", "N");

    // Disabled: every persisted row goes, the Channel entity Jellyfin owns stays.
    var disabledHarness = CleanupHarness(channelId, legacyRail, legacyStub, currentRail, currentTitle, staleStub, foreignRow);
    var invalidated = new List<Guid>();
    var disabled = new ScryerChannelCleanupService(
        disabledHarness.Contract,
        NullLogger<ScryerChannelCleanupService>.Instance,
        () => TvConfiguration(androidTvChannel: false),
        invalidated.Add);
    var swept = await disabled.SweepAsync(CancellationToken.None);
    // Jellyfin keeps serving a cached response that names deleted rows as an empty channel for
    // three hours, so the rows and the cache go together, once, and only when something went.
    Assert.True(invalidated.SequenceEqual(new[] { channelId }));
    Assert.Equal(
        Path.Combine("/cache", "channels", channelId.ToString("N")),
        ScryerChannelCleanupService.ResponseCacheDirectory("/cache", channelId));
    Assert.Equal(channelId, swept.ChannelId);
    Assert.Equal(5, swept.Found);
    Assert.Equal(5, swept.Deleted);
    Assert.Equal(0, swept.Failed);
    Assert.True(disabledHarness.Deleted.OrderBy(id => id).SequenceEqual(
        new[] { legacyRail, legacyStub, currentRail, currentTitle, staleStub }.OrderBy(id => id)));
    Assert.False(disabledHarness.Deleted.Contains(channelId));
    Assert.False(disabledHarness.Deleted.Contains(foreignRow));
    Assert.True(disabledHarness.Remaining.Any(item => item.Id == channelId && item is Channel));
    // The channel owns no files, and Scryer is never asked to delete anything.
    Assert.True(disabledHarness.DeleteOptionsUsed.All(options => !options.DeleteFileLocation && !options.DeleteFromExternalProvider));
    // Jellyfin's own channel id derivation, verbatim.
    Assert.Equal(("Channel Scryer Discovery", typeof(Channel)), disabledHarness.NewItemIdKeys[0]);
    Assert.True(disabledHarness.Queries[0].Recursive);
    Assert.True(disabledHarness.Queries[0].ChannelIds.SequenceEqual(new[] { channelId }));

    // Idempotent: a second sweep finds nothing and deletes nothing.
    var repeated = await disabled.SweepAsync(CancellationToken.None);
    Assert.Equal(0, repeated.Found);
    Assert.Equal(0, repeated.Deleted);
    Assert.Equal(5, disabledHarness.Deleted.Count);
    Assert.Equal(1, invalidated.Count);

    // Enabled: only the Series rows 0.1.14.0 wrote go; container rows keep their favourites.
    var enabledHarness = CleanupHarness(channelId, legacyRail, legacyStub, currentRail, currentTitle, staleStub, foreignRow);
    var enabled = new ScryerChannelCleanupService(
        enabledHarness.Contract,
        NullLogger<ScryerChannelCleanupService>.Instance,
        () => TvConfiguration(androidTvChannel: true));
    var legacyOnly = await enabled.SweepAsync(CancellationToken.None);
    // The guidance stub goes too: it describes a moment, not content, so it is never valid to keep.
    Assert.Equal(3, legacyOnly.Found);
    Assert.Equal(3, legacyOnly.Deleted);
    Assert.Equal(0, legacyOnly.Failed);
    Assert.True(enabledHarness.Deleted.OrderBy(id => id).SequenceEqual(new[] { legacyRail, legacyStub, staleStub }.OrderBy(id => id)));
    Assert.True(enabledHarness.Remaining.Any(item => item.Id == currentRail));
    Assert.True(enabledHarness.Remaining.Any(item => item.Id == currentTitle));

    // One unremovable row is counted and never aborts the sweep.
    var failingHarness = CleanupHarness(channelId, legacyRail, legacyStub, currentRail, currentTitle, staleStub, foreignRow);
    failingHarness.ThrowOnDelete.Add(currentRail);
    var failing = new ScryerChannelCleanupService(
        failingHarness.Contract,
        NullLogger<ScryerChannelCleanupService>.Instance,
        () => TvConfiguration(androidTvChannel: false),
        // A cache directory that cannot be removed is a debug line, never a failed sweep.
        _ => throw new IOException("cache busy"));
    var partial = await failing.SweepAsync(CancellationToken.None);
    Assert.Equal(5, partial.Found);
    Assert.Equal(4, partial.Deleted);
    Assert.Equal(1, partial.Failed);
    Assert.True(failingHarness.Deleted.OrderBy(id => id).SequenceEqual(
        new[] { legacyRail, legacyStub, currentTitle, staleStub }.OrderBy(id => id)));
    Assert.True(failingHarness.Remaining.Any(item => item.Id == currentRail));

    // Startup runs the sweep off StartAsync and never lets it escape.
    var startupHarness = CleanupHarness(channelId, legacyRail, legacyStub, currentRail, currentTitle, staleStub, foreignRow);
    var startup = new ScryerChannelCleanupService(
        startupHarness.Contract,
        NullLogger<ScryerChannelCleanupService>.Instance,
        () => TvConfiguration(androidTvChannel: false));
    await startup.StartAsync(CancellationToken.None);
    await WaitUntilAsync(() => startupHarness.Deleted.Count == 5);

    // Saving the configuration sweeps again, off the administrator's request thread.
    var reappeared = Guid.ParseExact("11111111111111111111111111111106", "N");
    startupHarness.Add(new Series { Id = reappeared, ChannelId = channelId, Name = "Re-fetched rail" });
    startup.OnConfigurationSaved();
    await WaitUntilAsync(() => startupHarness.Deleted.Contains(reappeared));

    await startup.StopAsync(CancellationToken.None);
    Assert.Equal(6, startupHarness.Deleted.Count);

    var services = new ServiceCollection();
    new PluginServiceRegistrator().RegisterServices(services, InterfaceProxy.Create<IServerApplicationHost>());
    Assert.True(services.Any(descriptor =>
        descriptor.ServiceType == typeof(IHostedService) &&
        descriptor.ImplementationType == typeof(ScryerChannelCleanupService)));
}

static ChannelLibraryHarness CleanupHarness(
    Guid channelId,
    Guid legacyRail,
    Guid legacyStub,
    Guid currentRail,
    Guid currentTitle,
    Guid staleStub,
    Guid foreignRow) =>
    ChannelLibraryHarness.Create(
        channelId,
        new Channel { Id = channelId, ChannelId = channelId, Name = ScryerDiscoveryChannel.ChannelName },
        new Series { Id = legacyRail, ChannelId = channelId, Name = "More like Dune" },
        new Series { Id = legacyStub, ChannelId = channelId, Name = "Connect Scryer in Jellyfin Web" },
        new Folder { Id = currentRail, ChannelId = channelId, Name = "For You" },
        new Folder { Id = currentTitle, ChannelId = channelId, Name = "Arrival" },
        // A container-typed guidance stub, the shape 0.1.15.0 wrote. Jellyfin copies the channel
        // item id into ExternalId, which is how cleanup recognises a stub that outlived its moment.
        new Folder
        {
            Id = staleStub,
            ChannelId = channelId,
            Name = "Connect Scryer in Jellyfin Web",
            ExternalId = ScryerDiscoveryChannel.MessageIdPrefix + "0f1e2d"
        },
        new Series { Id = foreignRow, ChannelId = Guid.ParseExact("99999999999999999999999999999999", "N"), Name = "Another channel" });

static PluginConfiguration TvConfiguration(bool androidTvChannel)
{
    var configuration = ValidPluginConfiguration();
    configuration.EnableDiscovery = true;
    configuration.EnableAndroidTvChannel = androidTvChannel;
    return configuration;
}

static async Task AndroidTvActionJournalAsync()
{
    const string userOne = "0123456789abcdef0123456789abcdef";
    const string userTwo = "11111111111111111111111111111111";
    var directory = Path.Combine(Path.GetTempPath(), "scryer-tv-journal-selftest-" + Guid.NewGuid().ToString("N"));
    var path = Path.Combine(directory, "journal.json");
    try
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 9, 2, 12, 0, 0, TimeSpan.Zero));
        var journal = new ScryerTvActionJournal(path, time);
        var first = new ScryerTvJournalEntry(userOne, "tmdb:movie:1", "MOVIE", Guid.NewGuid(), ScryerTvJournalState.Pending, time.GetUtcNow());
        Assert.Equal(ScryerTvJournalBeginResult.Started, await journal.BeginAsync(first, CancellationToken.None));
        Assert.Equal(ScryerTvJournalBeginResult.Pending, await journal.BeginAsync(first, CancellationToken.None));
        Assert.True(await journal.CompleteAsync(userOne, first.TargetKey, CancellationToken.None));

        var restarted = new ScryerTvActionJournal(path, time);
        Assert.Equal(ScryerTvJournalBeginResult.Completed, await restarted.BeginAsync(first, CancellationToken.None));
        Assert.True(await restarted.RearmAsync(userOne, first.TargetKey, CancellationToken.None));
        Assert.Equal(ScryerTvJournalBeginResult.Started, await restarted.BeginAsync(first, CancellationToken.None));

        var second = first with { JellyfinUserId = userTwo, JellyfinItemId = Guid.NewGuid() };
        Assert.Equal(ScryerTvJournalBeginResult.Started, await restarted.BeginAsync(second, CancellationToken.None));
        var pending = await new ScryerTvActionJournal(path, time).GetPendingAsync(CancellationToken.None);
        Assert.Equal(2, pending.Count);
        Assert.True(pending.Select(entry => entry.JellyfinUserId).OrderBy(value => value).SequenceEqual(new[] { userOne, userTwo }));
    }
    finally
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }
}

static async Task AndroidTvFavoriteWorkerAsync()
{
    var userId = Guid.ParseExact("0123456789abcdef0123456789abcdef", "N");
    var user = new User("tv-user", "test-auth", "test-reset") { Id = userId };
    var successItem = TvChannelItem(Guid.NewGuid(), "tmdb:movie:42", "MOVIE");
    var failureItem = TvChannelItem(Guid.NewGuid(), "tmdb:movie:43", "MOVIE");
    var userDataManager = UserDataManagerHarness.Create();
    var libraryManager = LibraryManagerHarness.Create(successItem, failureItem);
    var userManager = UserManagerHarness.Create(user);
    var sessionManager = SessionManagerHarness.Create();
    var responses = new Queue<string>(new[]
    {
        """{"data":{"discoveryItemDetail":{"targetKey":"tmdb:movie:42","targetKind":"MOVIE","displayTitle":"Answer","year":2026,"posterUrl":null,"overview":null,"rating":null,"ratingSources":[],"externalRatings":[],"externalIds":[{"source":"tmdb","id":"42"}]}}}""",
        """{"data":{"libraries":[{"id":"movies","facet":"MOVIE","name":"Movies","slug":"movies","isDefault":true,"qualityProfileId":"profile-hd","roots":[]}]}}""",
        """{"data":{"addTitle":{"title":{"id":"title","name":"Answer","libraryId":"movies","facet":"MOVIE","monitored":true},"metadataHydrationState":"READY","reusedExistingTitle":false}}}""",
        """{"data":{"discoveryItemDetail":{"targetKey":"tmdb:movie:43","targetKind":"MOVIE","displayTitle":"Other","year":2026,"posterUrl":null,"overview":null,"rating":null,"ratingSources":[],"externalRatings":[],"externalIds":[{"source":"tmdb","id":"43"}]}}}""",
        """{"data":{"libraries":[{"id":"one","facet":"MOVIE","name":"One","slug":"one","isDefault":true,"qualityProfileId":"p1","roots":[]},{"id":"two","facet":"MOVIE","name":"Two","slug":"two","isDefault":true,"qualityProfileId":"p2","roots":[]}]}}"""
    });
    var handler = new RecordingHandler(_ => JsonResponse(responses.Dequeue()));
    var graphql = new ScryerGraphqlService(new FixedConfigurationProvider(ValidOAuthConfiguration()), new TokenSession(), handler);
    var directory = Path.Combine(Path.GetTempPath(), "scryer-tv-worker-selftest-" + Guid.NewGuid().ToString("N"));
    var journalPath = Path.Combine(directory, "journal.json");
    var initialJournal = new ScryerTvActionJournal(journalPath, TimeProvider.System);
    userDataManager.Get(successItem).IsFavorite = true;
    Assert.Equal(
        ScryerTvJournalBeginResult.Started,
        await initialJournal.BeginAsync(new ScryerTvJournalEntry(
            userId.ToString("N"),
            "tmdb:movie:42",
            "MOVIE",
            successItem.Id,
            ScryerTvJournalState.Pending,
            DateTimeOffset.UtcNow), CancellationToken.None));
    var journal = new ScryerTvActionJournal(journalPath, TimeProvider.System);
    var worker = new ScryerTvFavoriteService(
        userDataManager.Contract,
        userManager.Contract,
        libraryManager.Contract,
        sessionManager.Contract,
        graphql,
        journal,
        NullLogger<ScryerTvFavoriteService>.Instance);

    try
    {
        await worker.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => sessionManager.Messages.Count == 1);
        userDataManager.Raise(userId, successItem, isFavorite: true);
        userDataManager.Raise(userId, successItem, isFavorite: true);
        await Task.Delay(50);
        Assert.True(userDataManager.Get(successItem).IsFavorite);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal("Added to Movies.", sessionManager.Messages.Single().Arguments["Text"]);

        userDataManager.Raise(userId, successItem, isFavorite: false);
        await Task.Delay(50);
        var rearmed = await journal.BeginAsync(new ScryerTvJournalEntry(
            userId.ToString("N"), "tmdb:movie:42", "MOVIE", successItem.Id,
            ScryerTvJournalState.Pending, DateTimeOffset.UtcNow), CancellationToken.None);
        Assert.Equal(ScryerTvJournalBeginResult.Started, rearmed);
        Assert.True(await journal.AbandonAsync(userId.ToString("N"), "tmdb:movie:42", CancellationToken.None));

        userDataManager.Raise(userId, failureItem, isFavorite: true);
        await WaitUntilAsync(() => sessionManager.Messages.Count == 2 && !userDataManager.Get(failureItem).IsFavorite);
        Assert.Equal(5, handler.Requests.Count);
        Assert.Equal("Configure exactly one default Scryer library for this media type.", sessionManager.Messages[1].Arguments["Text"]);
    }
    finally
    {
        await worker.StopAsync(CancellationToken.None);
        worker.Dispose();
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }
}

static Series TvChannelItem(Guid id, string targetKey, string targetKind) => new()
{
    Id = id,
    ChannelId = Guid.NewGuid(),
    Name = targetKey,
    ProviderIds = new Dictionary<string, string>
    {
        [ScryerDiscoveryChannel.TargetProviderId] = targetKey,
        [ScryerDiscoveryChannel.KindProviderId] = targetKind
    }
};

static async Task WaitUntilAsync(Func<bool> predicate)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
    while (!predicate())
    {
        await Task.Delay(10, timeout.Token);
    }
}

static async Task DetachedRevokeJournalAsync()
{
    const string jellyfinUserId = "0123456789abcdef0123456789abcdef";
    var dataPath = Path.Combine(Path.GetTempPath(), "scryer-plugin-selftest-" + Guid.NewGuid().ToString("N"));
    try
    {
        var store = TokenStore(dataPath);
        var grant = PendingRevoke(jellyfinUserId, "detached-refresh");
        Assert.True(await store.QuarantineDetachedAsync(grant, CancellationToken.None));

        var grantsPath = Path.Combine(dataPath, "plugins", "scryer", "oauth-grants");
        Assert.Equal(1, Directory.GetFiles(grantsPath, "*.revoke.dat.next").Length);
        var restartedStore = TokenStore(dataPath);
        var pendingUsers = await restartedStore.GetPendingUserIdsAsync(4, null, CancellationToken.None);
        Assert.Equal(jellyfinUserId, pendingUsers.Single());
        var discovered = await restartedStore.ReadDetachedQuarantinesAsync(jellyfinUserId, CancellationToken.None);
        Assert.Equal(1, discovered.Count);
        Assert.Equal("detached-refresh", discovered[0].RefreshToken);
        Assert.Equal(ScryerGrantLinkState.PendingRevoke, discovered[0].LinkState);
        Assert.Equal(0, Directory.GetFiles(grantsPath, "*.revoke.dat.next").Length);
        Assert.Equal(1, Directory.GetFiles(grantsPath, "*.revoke.dat").Length);

        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        var cleanup = SessionService(ValidOAuthConfiguration(), restartedStore, handler);
        var discarded = await cleanup.DiscardPendingLinkAsync(jellyfinUserId, CancellationToken.None);
        Assert.True(discarded.IsSuccess, discarded.Failure?.Code.ToString());
        Assert.False(discarded.Value == true);
        Assert.Equal(1, handler.Requests.Count);
        Assert.Equal("/oauth/revoke", handler.Requests[0].RequestUri!.AbsolutePath);
        Assert.Equal(0, Directory.GetFiles(grantsPath, "*.revoke.dat*").Length);
    }
    finally
    {
        if (Directory.Exists(dataPath)) Directory.Delete(dataPath, recursive: true);
    }
}

static async Task DetachedRetirementPreservesCurrentAsync()
{
    const string jellyfinUserId = "0123456789abcdef0123456789abcdef";
    var configuration = ValidOAuthConfiguration();
    var current = ActiveGrant(jellyfinUserId, configuration, "current-refresh");
    var store = new InMemoryTokenStore { Current = current };
    var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
    var service = SessionService(configuration, store, handler);

    var retired = await service.RetireIssuedRefreshTokenAsync(jellyfinUserId, configuration, "issued-refresh", CancellationToken.None);

    Assert.True(retired.IsSuccess, retired.Failure?.Code.ToString());
    Assert.Equal("current-refresh", store.Current!.RefreshToken);
    Assert.Equal(ScryerGrantLinkState.Active, store.Current.LinkState);
    Assert.Equal(0, store.DeleteCurrentCalls);
    Assert.Equal(1, store.QuarantineDetachedCalls);
    Assert.Equal(1, store.DeleteDetachedCalls);
    Assert.Equal(0, store.Detached.Count);
    Assert.Equal(1, handler.Requests.Count);
    Assert.Equal("/base/oauth/revoke", handler.Requests[0].RequestUri!.AbsolutePath);
    Assert.Contains("token=issued-refresh", handler.Requests[0].Content!);
}

static async Task DetachedDeletionFailureAsync()
{
    const string jellyfinUserId = "0123456789abcdef0123456789abcdef";
    var configuration = ValidOAuthConfiguration();
    var store = new InMemoryTokenStore
    {
        Current = ActiveGrant(jellyfinUserId, configuration, "current-refresh"),
        DeleteDetachedResult = false,
    };
    var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
    var service = SessionService(configuration, store, handler);

    var retired = await service.RetireIssuedRefreshTokenAsync(jellyfinUserId, configuration, "issued-refresh", CancellationToken.None);

    Assert.False(retired.IsSuccess);
    Assert.Equal(ScryerFailureCode.AuthorizationExpired, retired.Failure!.Code);
    Assert.Equal("current-refresh", store.Current!.RefreshToken);
    Assert.Equal(0, store.DeleteCurrentCalls);
    Assert.Equal(1, store.DeleteDetachedCalls);
    Assert.Equal(1, store.Detached.Count);
    Assert.Equal("issued-refresh", store.Detached[0].RefreshToken);
    Assert.Equal(ScryerGrantLinkState.PendingRevoke, store.Detached[0].LinkState);
    Assert.Equal(1, handler.Requests.Count);
}

static async Task DisconnectDetachedReadFailureAsync()
{
    const string jellyfinUserId = "0123456789abcdef0123456789abcdef";
    var configuration = ValidOAuthConfiguration();
    var store = new InMemoryTokenStore { Current = ActiveGrant(jellyfinUserId, configuration, "current-refresh") };
    var handler = new RecordingHandler(request => request.Method == HttpMethod.Get
        ? JsonResponse(ValidMetadataJson())
        : JsonResponse(TokenJson("library jellyfin-link")));
    var service = SessionService(configuration, store, handler);

    var lease = await service.GetAccessTokenAsync(jellyfinUserId, CancellationToken.None);
    Assert.True(lease.IsSuccess, lease.Failure?.Code.ToString());
    Assert.Equal("refresh", store.Current!.RefreshToken);
    Assert.Equal(2, handler.Requests.Count);
    store.ResetOperationCounts();
    store.ThrowOnReadDetached = true;

    var disconnected = await service.DisconnectAsync(jellyfinUserId, CancellationToken.None);

    Assert.False(disconnected.IsSuccess);
    Assert.Equal(ScryerFailureCode.InternalError, disconnected.Failure!.Code);
    Assert.Equal(0, store.ReadCurrentCalls);
    Assert.Equal(0, store.DeleteCurrentCalls);
    Assert.Equal("refresh", store.Current!.RefreshToken);
    Assert.Equal(ScryerGrantLinkState.Active, store.Current.LinkState);
    Assert.Equal(2, handler.Requests.Count);

    var afterFailure = await service.GetAccessTokenAsync(jellyfinUserId, CancellationToken.None);
    Assert.False(afterFailure.IsSuccess);
    Assert.Equal(ScryerFailureCode.AuthorizationExpired, afterFailure.Failure!.Code);
    Assert.Equal(2, handler.Requests.Count);
}

static async Task DisconnectCorruptDetachedRecordAsync()
{
    const string jellyfinUserId = "0123456789abcdef0123456789abcdef";
    var dataPath = Path.Combine(Path.GetTempPath(), "scryer-plugin-selftest-" + Guid.NewGuid().ToString("N"));
    try
    {
        var configuration = ValidOAuthConfiguration();
        var store = TokenStore(dataPath);
        Assert.True(await store.SaveAsync(ActiveGrant(jellyfinUserId, configuration, "current-refresh"), CancellationToken.None));
        var grantsPath = Path.Combine(dataPath, "plugins", "scryer", "oauth-grants");
        var corruptJournalPath = Path.Combine(grantsPath, "corrupt.revoke.dat.next");
        await File.WriteAllBytesAsync(corruptJournalPath, [0x01, 0x02, 0x03], CancellationToken.None);

        var handler = new RecordingHandler(_ => throw new InvalidOperationException("Disconnect must not contact Scryer after a detached-store failure."));
        var service = SessionService(configuration, store, handler);
        var disconnected = await service.DisconnectAsync(jellyfinUserId, CancellationToken.None);

        Assert.False(disconnected.IsSuccess);
        Assert.Equal(ScryerFailureCode.InternalError, disconnected.Failure!.Code);
        Assert.Equal(0, handler.Requests.Count);
        var current = await store.ReadCurrentAsync(jellyfinUserId, CancellationToken.None);
        Assert.Equal(ScryerGrantReadState.Found, current.State);
        Assert.Equal("current-refresh", current.Grant!.RefreshToken);
        Assert.Equal(1, Directory.GetFiles(grantsPath, "*.revoke.dat").Length);

        var afterFailure = await service.GetAccessTokenAsync(jellyfinUserId, CancellationToken.None);
        Assert.False(afterFailure.IsSuccess);
        Assert.Equal(ScryerFailureCode.AuthorizationExpired, afterFailure.Failure!.Code);
        Assert.Equal(0, handler.Requests.Count);
    }
    finally
    {
        if (Directory.Exists(dataPath)) Directory.Delete(dataPath, recursive: true);
    }
}

static async Task OAuthFlowBindingAsync()
{
    var dataPath = Path.Combine(Path.GetTempPath(), "scryer-plugin-selftest-" + Guid.NewGuid().ToString("N"));
    try
    {
        var configuration = ValidOAuthConfiguration();
        var session = new RecordingSession();
        var handler = new RecordingHandler(request => request.Method == HttpMethod.Get
            ? JsonResponse(ValidMetadataJson())
            : JsonResponse(TokenJson("library jellyfin-link")));
        var flow = new ScryerOAuthFlowService(
            new FixedConfigurationProvider(configuration),
            new ScryerOAuthMetadataClient(handler),
            session,
            new ScryerOAuthFlowStore(),
            ScryerDataProtection.Create(dataPath));

        var first = await flow.StartAsync("user-a", "#/scryer-calendar", CancellationToken.None);
        var second = await flow.StartAsync("user-b", null, CancellationToken.None);
        Assert.True(first.IsSuccess);
        Assert.True(second.IsSuccess);
        var firstState = QueryValue(first.Value!.AuthorizationUri, "state");
        var secondState = QueryValue(second.Value!.AuthorizationUri, "state");
        Assert.True(flow.TryGetCallbackCookie(firstState, out var callbackCookie));
        Assert.Equal(first.Value.CookieName, callbackCookie.Name);
        Assert.Equal("/", first.Value.CookiePath);
        Assert.Equal("/", callbackCookie.Path);

        var wrongBrowser = await flow.StageCallbackAsync(firstState, second.Value!.CookieValue, "first-code", null, CancellationToken.None);
        Assert.False(wrongBrowser.Success);
        Assert.Equal(ScryerFailureCode.AuthorizationExpired, wrongBrowser.Failure!.Code);
        Assert.True(flow.TryGetCallbackCookie(firstState, out _));
        var firstStage = await flow.StageCallbackAsync(firstState, first.Value.CookieValue, "first-code", null, CancellationToken.None);
        Assert.True(firstStage.Success, firstStage.Failure?.Code.ToString());
        Assert.Equal("/", firstStage.FinalizeCookiePath);

        var staged = await flow.StageCallbackAsync(secondState, second.Value.CookieValue, "second-code", null, CancellationToken.None);
        Assert.True(staged.Success, staged.Failure?.Code.ToString());
        var replayedCallback = await flow.StageCallbackAsync(secondState, second.Value.CookieValue, "second-code", null, CancellationToken.None);
        Assert.False(replayedCallback.Success);
        Assert.Equal(ScryerFailureCode.AuthorizationExpired, replayedCallback.Failure!.Code);
        var wrongUser = await flow.FinalizeAsync("user-other", staged.FinalizeCookieValue, CancellationToken.None);
        Assert.False(wrongUser.IsSuccess);
        Assert.Equal(ScryerFailureCode.AuthorizationExpired, wrongUser.Failure!.Code);
        Assert.Equal(0, session.ConnectCalls);
        var consumedByWrongUser = await flow.FinalizeAsync("user-b", staged.FinalizeCookieValue, CancellationToken.None);
        Assert.False(consumedByWrongUser.IsSuccess);
        Assert.Equal(ScryerFailureCode.AuthorizationExpired, consumedByWrongUser.Failure!.Code);

        var unsafeReturn = await flow.StartAsync("user-c", "#/home?scryer=requests&redirect=https://example.test", CancellationToken.None);
        Assert.False(unsafeReturn.IsSuccess);
        var successful = await flow.StartAsync("user-c", "#/home?scryer=requests", CancellationToken.None);
        var successfulState = QueryValue(successful.Value!.AuthorizationUri, "state");
        var successfulStage = await flow.StageCallbackAsync(successfulState, successful.Value.CookieValue, "third-code", null, CancellationToken.None);
        Assert.True(successfulStage.Success, successfulStage.Failure?.Code.ToString());
        Assert.Equal("#/home?scryer=requests", successfulStage.RedirectUri!.Fragment);
        var finalized = await flow.FinalizeAsync("user-c", successfulStage.FinalizeCookieValue, CancellationToken.None);
        Assert.True(finalized.IsSuccess, finalized.Failure?.Code.ToString());
        Assert.Equal(1, session.ConnectCalls);
        Assert.Equal("user-c", session.ConnectedUsers.Single());
        var replayedFinalize = await flow.FinalizeAsync("user-c", successfulStage.FinalizeCookieValue, CancellationToken.None);
        Assert.False(replayedFinalize.IsSuccess);
        Assert.Equal(ScryerFailureCode.AuthorizationExpired, replayedFinalize.Failure!.Code);
        Assert.Equal(1, session.ConnectCalls);
    }
    finally
    {
        if (Directory.Exists(dataPath)) Directory.Delete(dataPath, recursive: true);
    }
}

static async Task OAuthFlowExpiryAndCallbackHandlingAsync()
{
    var dataPath = Path.Combine(Path.GetTempPath(), "scryer-plugin-selftest-" + Guid.NewGuid().ToString("N"));
    try
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 9, 1, 12, 0, 0, TimeSpan.Zero));
        var configuration = ValidOAuthConfiguration();
        var session = new RecordingSession();
        var flow = new ScryerOAuthFlowService(
            new FixedConfigurationProvider(configuration),
            new ScryerOAuthMetadataClient(new RecordingHandler(request => request.Method == HttpMethod.Get
                ? JsonResponse(ValidMetadataJson())
                : JsonResponse(TokenJson("library jellyfin-link")))),
            session,
            new ScryerOAuthFlowStore(clock),
            ScryerDataProtection.Create(dataPath));

        var expired = await flow.StartAsync("expired-user", null, CancellationToken.None);
        Assert.True(expired.IsSuccess);
        var expiredState = QueryValue(expired.Value!.AuthorizationUri, "state");
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.False(flow.TryGetCallbackCookie(expiredState, out _));
        var expiredStage = await flow.StageCallbackAsync(expiredState, expired.Value.CookieValue, "oauth-code", null, CancellationToken.None);
        Assert.False(expiredStage.Success);
        Assert.Equal(ScryerFailureCode.AuthorizationExpired, expiredStage.Failure!.Code);

        var missing = await flow.StartAsync("missing-user", null, CancellationToken.None);
        Assert.True(missing.IsSuccess);
        var missingState = QueryValue(missing.Value!.AuthorizationUri, "state");
        var missingStage = await flow.StageCallbackAsync(missingState, missing.Value.CookieValue, null, null, CancellationToken.None);
        Assert.False(missingStage.Success);
        Assert.False(flow.TryGetCallbackCookie(missingState, out _));

        var contradictory = await flow.StartAsync("contradictory-user", null, CancellationToken.None);
        Assert.True(contradictory.IsSuccess);
        var contradictoryState = QueryValue(contradictory.Value!.AuthorizationUri, "state");
        var contradictoryStage = await flow.StageCallbackAsync(contradictoryState, contradictory.Value.CookieValue, "oauth-code", "access_denied", CancellationToken.None);
        Assert.False(contradictoryStage.Success);
        Assert.False(flow.TryGetCallbackCookie(contradictoryState, out _));

        var oversizedCode = await flow.StartAsync("oversized-code-user", null, CancellationToken.None);
        Assert.True(oversizedCode.IsSuccess);
        var oversizedCodeState = QueryValue(oversizedCode.Value!.AuthorizationUri, "state");
        var oversizedCodeStage = await flow.StageCallbackAsync(oversizedCodeState, oversizedCode.Value.CookieValue, new string('c', 2049), null, CancellationToken.None);
        Assert.False(oversizedCodeStage.Success);
        Assert.False(flow.TryGetCallbackCookie(oversizedCodeState, out _));

        var oversizedError = await flow.StartAsync("oversized-error-user", null, CancellationToken.None);
        Assert.True(oversizedError.IsSuccess);
        var oversizedErrorState = QueryValue(oversizedError.Value!.AuthorizationUri, "state");
        var oversizedErrorStage = await flow.StageCallbackAsync(oversizedErrorState, oversizedError.Value.CookieValue, null, new string('e', 129), CancellationToken.None);
        Assert.False(oversizedErrorStage.Success);
        Assert.False(flow.TryGetCallbackCookie(oversizedErrorState, out _));

        var protectedTarget = await flow.StartAsync("protected-target-user", null, CancellationToken.None);
        var wrongCookie = await flow.StartAsync("wrong-cookie-user", null, CancellationToken.None);
        Assert.True(protectedTarget.IsSuccess);
        Assert.True(wrongCookie.IsSuccess);
        var protectedTargetState = QueryValue(protectedTarget.Value!.AuthorizationUri, "state");
        var wrongCookieStage = await flow.StageCallbackAsync(protectedTargetState, wrongCookie.Value!.CookieValue, null, null, CancellationToken.None);
        Assert.False(wrongCookieStage.Success);
        Assert.True(flow.TryGetCallbackCookie(protectedTargetState, out _));

        var callbackError = await flow.StartAsync("error-user", null, CancellationToken.None);
        Assert.True(callbackError.IsSuccess);
        var callbackErrorState = QueryValue(callbackError.Value!.AuthorizationUri, "state");
        var errorStage = await flow.StageCallbackAsync(callbackErrorState, callbackError.Value.CookieValue, null, "access_denied", CancellationToken.None);
        Assert.True(errorStage.Success, errorStage.Failure?.Code.ToString());
        var errorFinalize = await flow.FinalizeAsync("error-user", errorStage.FinalizeCookieValue, CancellationToken.None);
        Assert.False(errorFinalize.IsSuccess);
        Assert.Equal(ScryerFailureCode.NotConnected, errorFinalize.Failure!.Code);
        var replay = await flow.FinalizeAsync("error-user", errorStage.FinalizeCookieValue, CancellationToken.None);
        Assert.False(replay.IsSuccess);
        Assert.Equal(ScryerFailureCode.AuthorizationExpired, replay.Failure!.Code);
        Assert.Equal(0, session.ConnectCalls);
    }
    finally
    {
        if (Directory.Exists(dataPath)) Directory.Delete(dataPath, recursive: true);
    }
}

static Task OAuthRedactionAsync()
{
    const string accessToken = "access-token-secret";
    const string refreshToken = "refresh-token-secret";
    const string authorizationCode = "authorization-code-secret";
    const string verifier = "pkce-verifier-secret";
    const string authorizationHeader = "Bearer authorization-header-secret";
    var secretFailure = new ScryerFailure(
        ScryerFailureCode.InternalError,
        string.Join(" ", accessToken, refreshToken, authorizationCode, verifier, authorizationHeader));
    var values = new[]
    {
        JsonSerializer.Serialize(new ScryerOAuthTokenSet(accessToken, refreshToken, DateTimeOffset.UtcNow.AddMinutes(5), "library jellyfin-link")),
        JsonSerializer.Serialize(new ScryerPkcePair(verifier, "public-challenge")),
        JsonSerializer.Serialize(ScryerOAuthCallbackStageResult.Failed(secretFailure)),
        JsonSerializer.Serialize(ScryerOAuthCallbackResult.Failed(secretFailure)),
        JsonSerializer.Serialize(secretFailure),
        JsonSerializer.Serialize(ScryerAuthStatusDto.Failed(secretFailure)),
        JsonSerializer.Serialize(ScryerFailureResponse.From(secretFailure)),
        secretFailure.ToString(),
        new ScryerOAuthTokenSet(accessToken, refreshToken, DateTimeOffset.UtcNow.AddMinutes(5), "library jellyfin-link").ToString(),
        new ScryerPkcePair(verifier, "public-challenge").ToString(),
        new ScryerOAuthCallbackStageResult(true, "#/scryer-discovery", null, "finalize-cookie", authorizationCode, "/", true, DateTimeOffset.UtcNow.AddMinutes(1), new Uri("https://jellyfin.example.test/web/index.html")).ToString(),
    };
    foreach (var value in values)
    {
        Assert.False(value.Contains(accessToken, StringComparison.Ordinal));
        Assert.False(value.Contains(refreshToken, StringComparison.Ordinal));
        Assert.False(value.Contains(authorizationCode, StringComparison.Ordinal));
        Assert.False(value.Contains(verifier, StringComparison.Ordinal));
        Assert.False(value.Contains(authorizationHeader, StringComparison.Ordinal));
    }

    return Task.CompletedTask;
}

static async Task PendingLinkOrderingAsync()
{
    const string jellyfinUserId = "0123456789abcdef0123456789abcdef";
    var configuration = ValidOAuthConfiguration();
    var store = new InMemoryTokenStore { PromotePendingResult = false };
    var events = store.Events;
    var handler = new RecordingHandler(request =>
    {
        events.Add(request.RequestUri!.AbsolutePath == "/base/oauth/revoke" ? "revoke" : "unexpected-request");
        return new HttpResponseMessage(HttpStatusCode.NoContent);
    });
    var link = new PendingObservingLinkService(store, events);
    var service = new ScryerUserSessionService(new FixedConfigurationProvider(configuration), new ScryerOAuthMetadataClient(handler), store, link);
    var tokenSet = new ScryerOAuthTokenSet("access", "refresh", DateTimeOffset.UtcNow.AddMinutes(5), "library jellyfin-link");

    var connected = await service.ConnectAsync(jellyfinUserId, configuration, tokenSet, CancellationToken.None);

    Assert.False(connected.IsSuccess);
    Assert.Equal(ScryerFailureCode.AuthorizationExpired, connected.Failure!.Code);
    Assert.True(link.SawPendingLink);
    Assert.Equal("save:PendingLink", events[0]);
    Assert.Equal("link", events[1]);
    Assert.Equal("promote", events[2]);
    Assert.Equal("quarantine:PendingRevoke", events[3]);
    Assert.Equal("revoke", events[4]);
    Assert.Equal("delete-current", events[5]);
    Assert.Equal(0, store.ActiveSaveCalls);
    Assert.True(store.Current is null);
}

static async Task AnonymousActivationAsync()
{
    const string jellyfinUserId = "0123456789abcdef0123456789abcdef";
    var configuration = ValidOAuthConfiguration();
    var store = new InMemoryTokenStore();
    var link = new CountingLinkService();
    var service = new ScryerUserSessionService(
        new FixedConfigurationProvider(configuration),
        new ScryerOAuthMetadataClient(new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.NoContent))),
        store,
        link);
    var tokenSet = new ScryerOAuthTokenSet("access", "refresh", DateTimeOffset.UtcNow.AddMinutes(5), "library");

    var connected = await service.ConnectAsync(jellyfinUserId, configuration, tokenSet, CancellationToken.None);
    var status = await service.GetGrantStatusAsync(jellyfinUserId, CancellationToken.None);

    Assert.True(connected.IsSuccess, connected.Failure?.Code.ToString());
    Assert.Equal(0, link.Calls);
    Assert.Equal(ScryerGrantLinkState.Active, store.Current!.LinkState);
    Assert.Equal(ScryerOAuthScopes.Library, store.Current.GrantedScope);
    Assert.True(status.IsSuccess, status.Failure?.Code.ToString());
    Assert.True(status.Value!.Connected);
    Assert.False(status.Value.AccountLinked);
}

static async Task TokenStoreUserIsolationAsync()
{
    const string firstUserId = "0123456789abcdef0123456789abcdef";
    const string secondUserId = "11111111111111111111111111111111";
    var dataPath = Path.Combine(Path.GetTempPath(), "scryer-plugin-selftest-" + Guid.NewGuid().ToString("N"));
    try
    {
        var configuration = ValidOAuthConfiguration();
        var store = TokenStore(dataPath);
        var first = ActiveGrant(firstUserId, configuration, "first-refresh");
        var second = ActiveGrant(secondUserId, configuration, "second-refresh", ScryerOAuthScopes.Library);
        Assert.True(await store.SaveAsync(first, CancellationToken.None));
        Assert.True(await store.SaveAsync(second, CancellationToken.None));
        var firstRead = await store.ReadCurrentAsync(firstUserId, CancellationToken.None);
        var secondRead = await store.ReadCurrentAsync(secondUserId, CancellationToken.None);
        Assert.Equal("first-refresh", firstRead.Grant!.RefreshToken);
        Assert.Equal("second-refresh", secondRead.Grant!.RefreshToken);
        Assert.Equal(ScryerOAuthScopes.Linked, firstRead.Grant.GrantedScope);
        Assert.Equal(ScryerOAuthScopes.Library, secondRead.Grant.GrantedScope);
        var wrongBinding = await store.ReadAsync(new ScryerGrantKey(firstUserId, first.Key.Authority, "other-client"), CancellationToken.None);
        Assert.Equal(ScryerGrantReadState.Missing, wrongBinding.State);
        Assert.True(await store.DeleteCurrentAsync(firstUserId, CancellationToken.None));
        Assert.Equal(ScryerGrantReadState.Missing, (await store.ReadCurrentAsync(firstUserId, CancellationToken.None)).State);
        Assert.Equal("second-refresh", (await store.ReadCurrentAsync(secondUserId, CancellationToken.None)).Grant!.RefreshToken);
    }
    finally
    {
        if (Directory.Exists(dataPath)) Directory.Delete(dataPath, recursive: true);
    }
}

static async Task TokenStoreVersionMigrationAsync()
{
    const string jellyfinUserId = "0123456789abcdef0123456789abcdef";
    var dataPath = Path.Combine(Path.GetTempPath(), "scryer-plugin-selftest-" + Guid.NewGuid().ToString("N"));
    try
    {
        var configuration = ValidOAuthConfiguration();
        var provider = ScryerDataProtection.Create(dataPath);
        var protector = provider.CreateProtector("Jellyfin.Plugin.Scryer", "OAuthRefreshGrant", "v1");
        var directory = Path.Combine(dataPath, "plugins", "scryer", "oauth-grants");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(
            directory,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(jellyfinUserId))).ToLowerInvariant() + ".dat");
        var versionTwo = JsonSerializer.Serialize(new
        {
            Version = 2,
            JellyfinUserId = jellyfinUserId,
            Authority = configuration.InternalAuthority.AbsoluteUri.TrimEnd('/'),
            ClientId = configuration.ClientId,
            RefreshToken = "version-two-refresh",
            UpdatedAt = DateTimeOffset.UtcNow,
            LinkState = ScryerGrantLinkState.Active.ToString(),
            LinkIdempotencyKey = (string?)null,
            LinkAttempts = 0,
        });
        await File.WriteAllBytesAsync(path, protector.Protect(Encoding.UTF8.GetBytes(versionTwo)));

        var store = new ScryerTokenStore(provider, ApplicationPathsProxy.Create(dataPath), NullLogger<ScryerTokenStore>.Instance);
        var read = await store.ReadCurrentAsync(jellyfinUserId, CancellationToken.None);
        Assert.Equal(ScryerGrantReadState.Found, read.State);
        Assert.Equal(ScryerOAuthScopes.Linked, read.Grant!.GrantedScope);
        Assert.True(await store.SaveAsync(read.Grant, CancellationToken.None));

        using var migrated = JsonDocument.Parse(Encoding.UTF8.GetString(protector.Unprotect(await File.ReadAllBytesAsync(path))));
        Assert.Equal(3, migrated.RootElement.GetProperty("Version").GetInt32());
        Assert.Equal(ScryerOAuthScopes.Linked, migrated.RootElement.GetProperty("GrantedScope").GetString());
    }
    finally
    {
        if (Directory.Exists(dataPath)) Directory.Delete(dataPath, recursive: true);
    }
}

static async Task PersistedKeyRingSurvivesRestartAsync()
{
    const string jellyfinUserId = "0123456789abcdef0123456789abcdef";
    var dataPath = Path.Combine(Path.GetTempPath(), "scryer-plugin-selftest-" + Guid.NewGuid().ToString("N"));
    try
    {
        var configuration = ValidOAuthConfiguration();
        // Two independently constructed stores stand in for two server processes over one data path.
        var store = TokenStore(dataPath);
        Assert.True(await store.SaveAsync(ActiveGrant(jellyfinUserId, configuration, "persisted-refresh"), CancellationToken.None));

        var restarted = TokenStore(dataPath);
        var read = await restarted.ReadCurrentAsync(jellyfinUserId, CancellationToken.None);
        Assert.Equal(ScryerGrantReadState.Found, read.State);
        Assert.Equal("persisted-refresh", read.Grant!.RefreshToken);
        Assert.Equal(ScryerGrantLinkState.Active, read.Grant.LinkState);

        Assert.True(Directory.Exists(ScryerDataProtection.GetKeyRingDirectory(dataPath)));
        Assert.True(Directory.GetFiles(ScryerDataProtection.GetKeyRingDirectory(dataPath), "*.xml").Length > 0);
    }
    finally
    {
        if (Directory.Exists(dataPath)) Directory.Delete(dataPath, recursive: true);
    }
}

static async Task UndecryptableGrantIsQuarantinedAsync()
{
    const string jellyfinUserId = "0123456789abcdef0123456789abcdef";
    var dataPath = Path.Combine(Path.GetTempPath(), "scryer-plugin-selftest-" + Guid.NewGuid().ToString("N"));
    var foreignKeyPath = Path.Combine(Path.GetTempPath(), "scryer-plugin-selftest-" + Guid.NewGuid().ToString("N"));
    try
    {
        var configuration = ValidOAuthConfiguration();
        Assert.True(await TokenStore(dataPath).SaveAsync(
            ActiveGrant(jellyfinUserId, configuration, "orphaned-refresh"), CancellationToken.None));

        var grantsPath = Path.Combine(dataPath, "plugins", "scryer", "oauth-grants");
        Assert.Equal(1, Directory.GetFiles(grantsPath, "*.dat").Length);

        // A different key ring is exactly what an ephemeral provider looks like after a restart.
        var stranded = TokenStore(dataPath, foreignKeyPath);
        var read = await stranded.ReadCurrentAsync(jellyfinUserId, CancellationToken.None);
        Assert.Equal(ScryerGrantReadState.Corrupt, read.State);
        Assert.True(read.Grant is null);

        Assert.Equal(0, Directory.GetFiles(grantsPath, "*.dat").Length);
        Assert.Equal(1, Directory.GetFiles(grantsPath, "*.undecryptable-*").Length);
    }
    finally
    {
        if (Directory.Exists(dataPath)) Directory.Delete(dataPath, recursive: true);
        if (Directory.Exists(foreignKeyPath)) Directory.Delete(foreignKeyPath, recursive: true);
    }
}

static async Task SingleFlightRefreshAsync()
{
    const string jellyfinUserId = "0123456789abcdef0123456789abcdef";
    var configuration = ValidOAuthConfiguration();
    var saveStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var allowSave = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var store = new InMemoryTokenStore
    {
        Current = ActiveGrant(jellyfinUserId, configuration, "current-refresh"),
        SaveStarted = saveStarted,
        AllowSave = allowSave,
    };
    var handler = new RecordingHandler(request => request.Method == HttpMethod.Get
        ? JsonResponse(ValidMetadataJson())
        : JsonResponse(TokenJson("library jellyfin-link")));
    var service = SessionService(configuration, store, handler);

    var first = service.GetAccessTokenAsync(jellyfinUserId, CancellationToken.None);
    await saveStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
    var second = service.GetAccessTokenAsync(jellyfinUserId, CancellationToken.None);
    Assert.False(first.IsCompleted);
    Assert.False(second.IsCompleted);
    Assert.Equal("current-refresh", store.Current!.RefreshToken);
    Assert.Equal(2, handler.Requests.Count);
    allowSave.SetResult(true);

    var results = await Task.WhenAll(first, second);
    Assert.True(results.All(result => result.IsSuccess));
    Assert.True(results.All(result => result.Value!.AccessToken == "access"));
    Assert.Equal(1, store.SaveCalls);
    Assert.Equal(1, store.ActiveSaveCalls);
    Assert.Equal("refresh", store.Current!.RefreshToken);
    Assert.Equal(2, handler.Requests.Count);
}

static async Task RefreshScopePreservationAsync()
{
    const string jellyfinUserId = "0123456789abcdef0123456789abcdef";
    var configuration = ValidOAuthConfiguration();
    var changedStore = new InMemoryTokenStore
    {
        Current = ActiveGrant(jellyfinUserId, configuration, "current-refresh", ScryerOAuthScopes.Library),
    };
    var changedHandler = new RecordingHandler(request => request.Method == HttpMethod.Get
        ? JsonResponse(ValidMetadataJson())
        : request.RequestUri!.AbsolutePath == "/base/oauth/token"
            ? JsonResponse(TokenJson(ScryerOAuthScopes.Linked))
            : new HttpResponseMessage(HttpStatusCode.NoContent));
    var changed = await SessionService(configuration, changedStore, changedHandler)
        .GetAccessTokenAsync(jellyfinUserId, CancellationToken.None);

    Assert.False(changed.IsSuccess);
    Assert.Equal(ScryerFailureCode.AuthorizationExpired, changed.Failure!.Code);
    Assert.True(changedStore.Current is null);

    var exactStore = new InMemoryTokenStore
    {
        Current = ActiveGrant(jellyfinUserId, configuration, "current-refresh", ScryerOAuthScopes.Library),
    };
    var exactHandler = new RecordingHandler(request => request.Method == HttpMethod.Get
        ? JsonResponse(ValidMetadataJson())
        : JsonResponse(TokenJson(ScryerOAuthScopes.Library)));
    var exact = await SessionService(configuration, exactStore, exactHandler)
        .GetAccessTokenAsync(jellyfinUserId, CancellationToken.None);

    Assert.True(exact.IsSuccess, exact.Failure?.Code.ToString());
    Assert.Equal(ScryerOAuthScopes.Library, exactStore.Current!.GrantedScope);
}

static async Task FailedRefreshPersistenceAsync()
{
    await AssertFailedRefreshPersistenceAsync(saveResult: false, saveException: null, quarantineResult: true);
    await AssertFailedRefreshPersistenceAsync(saveResult: true, saveException: new IOException("test persistence failure"), quarantineResult: true);
    await AssertFailedRefreshPersistenceAsync(saveResult: false, saveException: null, quarantineResult: false);
}

static async Task AssertFailedRefreshPersistenceAsync(bool saveResult, Exception? saveException, bool quarantineResult)
{
    const string jellyfinUserId = "0123456789abcdef0123456789abcdef";
    var configuration = ValidOAuthConfiguration();
    var saveStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var allowSave = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var store = new InMemoryTokenStore
    {
        Current = ActiveGrant(jellyfinUserId, configuration, "current-refresh"),
        SaveResult = saveResult,
        SaveException = saveException,
        QuarantineResult = quarantineResult,
        SaveStarted = saveStarted,
        AllowSave = allowSave,
    };
    var sawCurrentTombstoneAtRevoke = false;
    var handler = new RecordingHandler(request =>
    {
        if (request.Method == HttpMethod.Get) return JsonResponse(ValidMetadataJson());
        if (request.RequestUri!.AbsolutePath == "/base/oauth/token") return JsonResponse(TokenJson("library jellyfin-link"));
        sawCurrentTombstoneAtRevoke = store.Current?.RefreshToken == "refresh" && store.Current.LinkState == ScryerGrantLinkState.PendingRevoke;
        return new HttpResponseMessage(HttpStatusCode.NoContent);
    });
    var service = SessionService(configuration, store, handler);

    var first = service.GetAccessTokenAsync(jellyfinUserId, CancellationToken.None);
    await saveStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
    var second = service.GetAccessTokenAsync(jellyfinUserId, CancellationToken.None);
    Assert.False(first.IsCompleted);
    Assert.False(second.IsCompleted);
    allowSave.SetResult(true);

    var results = await Task.WhenAll(first, second);
    Assert.True(results.All(result => !result.IsSuccess));
    Assert.Equal(1, store.SaveCalls);
    Assert.Equal(1, store.ActiveSaveCalls);
    Assert.Equal(0, store.QuarantineDetachedCalls);
    Assert.Equal(0, store.DeleteDetachedCalls);
    if (quarantineResult)
    {
        Assert.Equal(ScryerFailureCode.AuthorizationExpired, results[0].Failure!.Code);
        Assert.Equal(ScryerFailureCode.NotConnected, results[1].Failure!.Code);
        Assert.True(sawCurrentTombstoneAtRevoke);
        Assert.Equal(1, store.DeleteCurrentCalls);
        Assert.True(store.Current is null);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal("/base/oauth/revoke", handler.Requests.Last().RequestUri!.AbsolutePath);
    }
    else
    {
        Assert.True(results.All(result => result.Failure!.Code == ScryerFailureCode.AuthorizationExpired));
        Assert.False(sawCurrentTombstoneAtRevoke);
        Assert.Equal(0, store.DeleteCurrentCalls);
        Assert.Equal("current-refresh", store.Current!.RefreshToken);
        Assert.Equal(ScryerGrantLinkState.Active, store.Current.LinkState);
        Assert.Equal(2, handler.Requests.Count);
    }
}

static ScryerRefreshGrant ActiveGrant(
    string jellyfinUserId,
    ScryerOAuthConfiguration configuration,
    string refreshToken,
    string grantedScope = ScryerOAuthScopes.Linked) =>
    new(
        ScryerGrantKey.Create(jellyfinUserId, configuration),
        refreshToken,
        DateTimeOffset.UtcNow,
        ScryerGrantLinkState.Active,
        grantedScope: grantedScope);

static ScryerRefreshGrant PendingRevoke(string jellyfinUserId, string refreshToken) =>
    new(new ScryerGrantKey(jellyfinUserId, "https://scryer.example.test", "jellyfin-plugin"), refreshToken, DateTimeOffset.UtcNow, ScryerGrantLinkState.PendingRevoke);

/// <summary>
/// Builds a store over the production key-ring factory so the tests exercise the persisted
/// provider the server uses, not a locally constructed one. Pass a separate keyPath to simulate a
/// key ring that no longer matches the stored grants.
/// </summary>
static ScryerTokenStore TokenStore(string dataPath, string? keyPath = null) => new(
    ScryerDataProtection.Create(keyPath ?? dataPath),
    ApplicationPathsProxy.Create(dataPath),
    NullLogger<ScryerTokenStore>.Instance);

static ScryerUserSessionService SessionService(ScryerOAuthConfiguration configuration, IScryerTokenStore store, HttpMessageHandler handler) =>
    new(new FixedConfigurationProvider(configuration), new ScryerOAuthMetadataClient(handler), store, new NeverLinkService());

static string QueryValue(Uri uri, string key) => uri.Query.TrimStart('?').Split('&')
    .Select(value => value.Split('=', 2))
    .Where(parts => parts.Length == 2 && string.Equals(Uri.UnescapeDataString(parts[0]), key, StringComparison.Ordinal))
    .Select(parts => Uri.UnescapeDataString(parts[1]))
    .Single();

static T Controller<T>(T controller, ClaimsPrincipal user) where T : ControllerBase
{
    controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } };
    return controller;
}

static ClaimsPrincipal Principal(string userId, string apiKey) => new(Identity(userId, apiKey));
static ClaimsIdentity Identity(string userId, string apiKey) => new(new[]
{
    new Claim("Jellyfin-UserId", userId),
    new Claim("Jellyfin-IsApiKey", apiKey),
}, "test");

static PluginConfiguration ValidPluginConfiguration() => new()
{
    ScryerInternalBaseUrl = "http://127.0.0.1:41111/base",
    AllowInsecureInternalScryerHttp = true,
    ScryerPublicBaseUrl = "https://scryer.example.test",
    JellyfinPublicBaseUrl = "https://jellyfin.example.test/base",
    OAuthClientId = "jellyfin-plugin",
};

static ScryerOAuthConfiguration ValidOAuthConfiguration() => ScryerOAuthConfiguration.FromPluginConfiguration(ValidPluginConfiguration()).Value!;

static ScryerOAuthMetadata FixedMetadata(ScryerOAuthConfiguration configuration) => new(
    new Uri(configuration.PublicAuthority, "oauth/authorize"),
    new Uri(configuration.InternalAuthority, "oauth/token"),
    new Uri(configuration.InternalAuthority, "oauth/revoke"),
    configuration.PublicAuthority.AbsoluteUri.TrimEnd('/'));

static string ValidMetadataJson(
    string? tokenEndpoint = null,
    string origin = "https://scryer.example.test",
    string basePath = "",
    string scopes = """["library","jellyfin-link"]""") => $$"""
    {"issuer":"{{origin}}","authorization_endpoint":"{{origin}}{{basePath}}/oauth/authorize","token_endpoint":"{{tokenEndpoint ?? origin + basePath + "/oauth/token"}}","revocation_endpoint":"{{origin}}{{basePath}}/oauth/revoke","response_types_supported":["code"],"grant_types_supported":["authorization_code","refresh_token"],"scopes_supported":{{scopes}},"code_challenge_methods_supported":["S256"],"token_endpoint_auth_methods_supported":["none"],"revocation_endpoint_auth_methods_supported":["none"]}
    """;

static string TokenJson(string scope) => $$"""{"access_token":"access","refresh_token":"refresh","token_type":"Bearer","expires_in":300,"scope":"{{scope}}"}""";
static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
static bool IsPkceCharacter(char value) => char.IsAsciiLetterOrDigit(value) || value is '-' or '.' or '_' or '~';
static string Base64Url(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

sealed record RecordedRequest(Uri? RequestUri, AuthenticationHeaderValue? Authorization, string? Content);

sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
{
    public List<RecordedRequest> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var content = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var authorization = request.Headers.Authorization is null
            ? null
            : new AuthenticationHeaderValue(request.Headers.Authorization.Scheme, request.Headers.Authorization.Parameter);
        Requests.Add(new RecordedRequest(request.RequestUri, authorization, content));
        return responder(request);
    }
}

sealed class SingleClientFactory(HttpMessageHandler handler) : IHttpClientFactory
{
    private readonly HttpClient _client = new(handler, disposeHandler: false);
    public HttpClient CreateClient(string name) => _client;
}

sealed class FixedConfigurationProvider(ScryerOAuthConfiguration configuration) : IScryerOAuthConfigurationProvider
{
    public ScryerResult<ScryerOAuthConfiguration> GetConfiguration() => ScryerResult<ScryerOAuthConfiguration>.Success(configuration);
}

sealed class NeverLinkService : IScryerJellyfinLinkService
{
    public Task<ScryerResult<bool>> LinkAsync(ScryerOAuthConfiguration configuration, string jellyfinUserId, ScryerAccessTokenLease lease, CancellationToken cancellationToken) =>
        Task.FromResult(ScryerResult<bool>.Fail(ScryerFailure.Internal));
}

sealed class CountingLinkService : IScryerJellyfinLinkService
{
    public int Calls { get; private set; }

    public Task<ScryerResult<bool>> LinkAsync(ScryerOAuthConfiguration configuration, string jellyfinUserId, ScryerAccessTokenLease lease, CancellationToken cancellationToken)
    {
        Calls++;
        return Task.FromResult(ScryerResult<bool>.Success(true));
    }
}

sealed class PendingObservingLinkService(InMemoryTokenStore store, List<string> events) : IScryerJellyfinLinkService
{
    public bool SawPendingLink { get; private set; }

    public Task<ScryerResult<bool>> LinkAsync(ScryerOAuthConfiguration configuration, string jellyfinUserId, ScryerAccessTokenLease lease, CancellationToken cancellationToken)
    {
        events.Add("link");
        SawPendingLink = store.Current?.Key.JellyfinUserId == jellyfinUserId && store.Current.LinkState == ScryerGrantLinkState.PendingLink;
        return Task.FromResult(ScryerResult<bool>.Success(true));
    }
}

sealed class RecordingSession : IScryerUserSessionService
{
    public int ConnectCalls { get; private set; }
    public List<string> ConnectedUsers { get; } = [];

    public Task<ScryerResult<ScryerAccessTokenLease>> GetAccessTokenAsync(string jellyfinUserId, CancellationToken cancellationToken) =>
        Task.FromResult(ScryerResult<ScryerAccessTokenLease>.Fail(ScryerFailure.NotConnected));

    public Task<ScryerResult<bool>> ConnectAsync(string jellyfinUserId, ScryerOAuthConfiguration expectedConfiguration, ScryerOAuthTokenSet tokenSet, CancellationToken cancellationToken)
    {
        ConnectCalls++;
        ConnectedUsers.Add(jellyfinUserId);
        return Task.FromResult(ScryerResult<bool>.Success(true));
    }

    public Task<ScryerResult<bool>> RetireIssuedRefreshTokenAsync(string jellyfinUserId, ScryerOAuthConfiguration configuration, string refreshToken, CancellationToken cancellationToken) =>
        Task.FromResult(ScryerResult<bool>.Success(true));

    public Task<ScryerResult<bool>> DisconnectAsync(string jellyfinUserId, CancellationToken cancellationToken) =>
        Task.FromResult(ScryerResult<bool>.Success(true));

    public Task<ScryerResult<bool>> HasGrantAsync(string jellyfinUserId, CancellationToken cancellationToken) =>
        Task.FromResult(ScryerResult<bool>.Success(false));

    public Task<ScryerResult<ScryerGrantStatus>> GetGrantStatusAsync(string jellyfinUserId, CancellationToken cancellationToken) =>
        Task.FromResult(ScryerResult<ScryerGrantStatus>.Success(new ScryerGrantStatus(false, false)));

    public Task<ScryerResult<bool>> DiscardPendingLinkAsync(string jellyfinUserId, CancellationToken cancellationToken) =>
        Task.FromResult(ScryerResult<bool>.Success(true));
}

sealed class TokenSession : IScryerUserSessionService
{
    public Task<ScryerResult<ScryerAccessTokenLease>> GetAccessTokenAsync(string jellyfinUserId, CancellationToken cancellationToken) =>
        Task.FromResult(ScryerResult<ScryerAccessTokenLease>.Success(new ScryerAccessTokenLease("access-token", DateTimeOffset.UtcNow.AddMinutes(5))));

    public Task<ScryerResult<bool>> ConnectAsync(string jellyfinUserId, ScryerOAuthConfiguration expectedConfiguration, ScryerOAuthTokenSet tokenSet, CancellationToken cancellationToken) =>
        Task.FromResult(ScryerResult<bool>.Success(true));

    public Task<ScryerResult<bool>> RetireIssuedRefreshTokenAsync(string jellyfinUserId, ScryerOAuthConfiguration configuration, string refreshToken, CancellationToken cancellationToken) =>
        Task.FromResult(ScryerResult<bool>.Success(true));

    public Task<ScryerResult<bool>> DisconnectAsync(string jellyfinUserId, CancellationToken cancellationToken) =>
        Task.FromResult(ScryerResult<bool>.Success(true));

    public Task<ScryerResult<bool>> HasGrantAsync(string jellyfinUserId, CancellationToken cancellationToken) =>
        Task.FromResult(ScryerResult<bool>.Success(true));

    public Task<ScryerResult<ScryerGrantStatus>> GetGrantStatusAsync(string jellyfinUserId, CancellationToken cancellationToken) =>
        Task.FromResult(ScryerResult<ScryerGrantStatus>.Success(new ScryerGrantStatus(true, true)));

    public Task<ScryerResult<bool>> DiscardPendingLinkAsync(string jellyfinUserId, CancellationToken cancellationToken) =>
        Task.FromResult(ScryerResult<bool>.Success(true));
}

sealed class UnlinkedSession : IScryerUserSessionService
{
    public Task<ScryerResult<ScryerAccessTokenLease>> GetAccessTokenAsync(string jellyfinUserId, CancellationToken cancellationToken) =>
        Task.FromResult(ScryerResult<ScryerAccessTokenLease>.Fail(ScryerFailure.NotConnected));

    public Task<ScryerResult<bool>> ConnectAsync(string jellyfinUserId, ScryerOAuthConfiguration expectedConfiguration, ScryerOAuthTokenSet tokenSet, CancellationToken cancellationToken) =>
        Task.FromResult(ScryerResult<bool>.Fail(ScryerFailure.NotConnected));

    public Task<ScryerResult<bool>> RetireIssuedRefreshTokenAsync(string jellyfinUserId, ScryerOAuthConfiguration configuration, string refreshToken, CancellationToken cancellationToken) =>
        Task.FromResult(ScryerResult<bool>.Success(true));

    public Task<ScryerResult<bool>> DisconnectAsync(string jellyfinUserId, CancellationToken cancellationToken) =>
        Task.FromResult(ScryerResult<bool>.Success(true));

    public Task<ScryerResult<bool>> HasGrantAsync(string jellyfinUserId, CancellationToken cancellationToken) =>
        Task.FromResult(ScryerResult<bool>.Success(false));

    public Task<ScryerResult<ScryerGrantStatus>> GetGrantStatusAsync(string jellyfinUserId, CancellationToken cancellationToken) =>
        Task.FromResult(ScryerResult<ScryerGrantStatus>.Success(new ScryerGrantStatus(false, false)));

    public Task<ScryerResult<bool>> DiscardPendingLinkAsync(string jellyfinUserId, CancellationToken cancellationToken) =>
        Task.FromResult(ScryerResult<bool>.Success(true));
}

static class InterfaceProxy
{
    public static T Create<T>() where T : class => DispatchProxy.Create<T, NullInterfaceProxy>();

    private class NullInterfaceProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var returnType = targetMethod?.ReturnType;
            if (returnType is null || returnType == typeof(void)) return null;
            if (returnType.IsValueType) return Activator.CreateInstance(returnType);
            return null;
        }
    }
}

class UserDataManagerHarness : DispatchProxy
{
    private readonly Dictionary<Guid, UserItemData> _data = new();
    private EventHandler<UserDataSaveEventArgs>? _saved;

    public IUserDataManager Contract { get; private set; } = null!;

    public static UserDataManagerHarness Create()
    {
        var contract = DispatchProxy.Create<IUserDataManager, UserDataManagerHarness>();
        var harness = (UserDataManagerHarness)(object)contract;
        harness.Contract = contract;
        return harness;
    }

    public UserItemData Get(BaseItem item) => _data.TryGetValue(item.Id, out var data)
        ? data
        : _data[item.Id] = new UserItemData { Key = item.Id.ToString("N") };

    public void Raise(Guid userId, BaseItem item, bool isFavorite)
    {
        var data = Get(item);
        data.IsFavorite = isFavorite;
        _saved?.Invoke(this, new UserDataSaveEventArgs
        {
            UserId = userId,
            Item = item,
            UserData = data,
            SaveReason = UserDataSaveReason.UpdateUserRating,
            Keys = new List<string> { "IsFavorite" }
        });
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        switch (targetMethod?.Name)
        {
            case "add_UserDataSaved":
                _saved += (EventHandler<UserDataSaveEventArgs>)args![0]!;
                return null;
            case "remove_UserDataSaved":
                _saved -= (EventHandler<UserDataSaveEventArgs>)args![0]!;
                return null;
            case "GetUserData":
                return Get((BaseItem)args![1]!);
            case "SaveUserData":
                var item = (BaseItem)args![1]!;
                var data = (UserItemData)args[2]!;
                _data[item.Id] = data;
                Raise(((User)args[0]!).Id, item, data.IsFavorite);
                return null;
            default:
                return ProxyDefaults.Value(targetMethod?.ReturnType);
        }
    }
}

class UserManagerHarness : DispatchProxy
{
    private User _user = null!;
    public IUserManager Contract { get; private set; } = null!;

    public static UserManagerHarness Create(User user)
    {
        var contract = DispatchProxy.Create<IUserManager, UserManagerHarness>();
        var harness = (UserManagerHarness)(object)contract;
        harness.Contract = contract;
        harness._user = user;
        return harness;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
        targetMethod?.Name == "GetUserById" && args![0] is Guid id && id == _user.Id
            ? _user
            : ProxyDefaults.Value(targetMethod?.ReturnType);
}

class LibraryManagerHarness : DispatchProxy
{
    private Dictionary<Guid, BaseItem> _items = new();
    public ILibraryManager Contract { get; private set; } = null!;

    public static LibraryManagerHarness Create(params BaseItem[] items)
    {
        var contract = DispatchProxy.Create<ILibraryManager, LibraryManagerHarness>();
        var harness = (LibraryManagerHarness)(object)contract;
        harness.Contract = contract;
        harness._items = items.ToDictionary(item => item.Id);
        return harness;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod?.Name == "GetItemById" && args![0] is Guid id && _items.TryGetValue(id, out var item))
        {
            return item;
        }

        return targetMethod?.Name == "GetItemList"
            ? Array.Empty<BaseItem>()
            : ProxyDefaults.Value(targetMethod?.ReturnType);
    }
}

/// <summary>Recording ILibraryManager for the channel cleanup sweep.</summary>
class ChannelLibraryHarness : DispatchProxy
{
    private readonly List<BaseItem> _items = new();
    private Guid _channelId;
    public ILibraryManager Contract { get; private set; } = null!;
    public List<Guid> Deleted { get; } = new();
    public List<DeleteOptions> DeleteOptionsUsed { get; } = new();
    public List<InternalItemsQuery> Queries { get; } = new();
    public List<(string Key, Type Type)> NewItemIdKeys { get; } = new();
    public HashSet<Guid> ThrowOnDelete { get; } = new();
    public IReadOnlyList<BaseItem> Remaining => _items;

    public void Add(BaseItem item) => _items.Add(item);

    public static ChannelLibraryHarness Create(Guid channelId, params BaseItem[] items)
    {
        var contract = DispatchProxy.Create<ILibraryManager, ChannelLibraryHarness>();
        var harness = (ChannelLibraryHarness)(object)contract;
        harness.Contract = contract;
        harness._channelId = channelId;
        harness._items.AddRange(items);
        return harness;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        switch (targetMethod?.Name)
        {
            case "GetNewItemId":
                var key = (string)args![0]!;
                var type = (Type)args[1]!;
                NewItemIdKeys.Add((key, type));
                // Only Jellyfin's exact derivation resolves to the channel this harness holds.
                return string.Equals(key, "Channel " + ScryerDiscoveryChannel.ChannelName, StringComparison.Ordinal) && type == typeof(Channel)
                    ? _channelId
                    : Guid.NewGuid();
            case "GetItemList":
                var query = (InternalItemsQuery)args![0]!;
                Queries.Add(query);
                return _items.Where(item => query.ChannelIds.Contains(item.ChannelId)).ToArray();
            case "DeleteItem":
                var item = (BaseItem)args![0]!;
                if (ThrowOnDelete.Contains(item.Id))
                {
                    throw new InvalidOperationException("test delete failure");
                }

                DeleteOptionsUsed.Add((DeleteOptions)args[1]!);
                Deleted.Add(item.Id);
                _items.RemoveAll(existing => existing.Id == item.Id);
                return null;
            default:
                return ProxyDefaults.Value(targetMethod?.ReturnType);
        }
    }
}

class SessionManagerHarness : DispatchProxy
{
    public ISessionManager Contract { get; private set; } = null!;
    public List<GeneralCommand> Messages { get; } = new();

    public static SessionManagerHarness Create()
    {
        var contract = DispatchProxy.Create<ISessionManager, SessionManagerHarness>();
        var harness = (SessionManagerHarness)(object)contract;
        harness.Contract = contract;
        return harness;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod?.Name == "SendMessageToUserSessions")
        {
            if (args![2] is GeneralCommand command) Messages.Add(command);
            return Task.CompletedTask;
        }

        if (targetMethod?.Name == "get_Sessions") return Array.Empty<SessionInfo>();
        return ProxyDefaults.Value(targetMethod?.ReturnType);
    }
}

static class ProxyDefaults
{
    public static object? Value(Type? type)
    {
        if (type is null || type == typeof(void)) return null;
        if (type == typeof(Task)) return Task.CompletedTask;
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>))
        {
            return typeof(Task).GetMethod(nameof(Task.FromResult))!
                .MakeGenericMethod(type.GenericTypeArguments[0])
                .Invoke(null, new[] { Value(type.GenericTypeArguments[0]) });
        }

        return type.IsValueType ? Activator.CreateInstance(type) : null;
    }
}

sealed class InMemoryTokenStore : IScryerTokenStore
{
    public bool HasStoredGrant(string jellyfinUserId) => Current is not null;

    public ScryerRefreshGrant? Current { get; set; }
    public List<ScryerRefreshGrant> Detached { get; } = [];
    public List<string> Events { get; } = [];
    public bool DeleteDetachedResult { get; set; } = true;
    public bool PromotePendingResult { get; set; } = true;
    public bool SaveResult { get; set; } = true;
    public bool QuarantineResult { get; set; } = true;
    public bool ThrowOnReadDetached { get; set; }
    public Exception? SaveException { get; set; }
    public TaskCompletionSource<bool>? SaveStarted { get; set; }
    public TaskCompletionSource<bool>? AllowSave { get; set; }
    public int ReadCurrentCalls { get; private set; }
    public int DeleteCurrentCalls { get; private set; }
    public int QuarantineDetachedCalls { get; private set; }
    public int DeleteDetachedCalls { get; private set; }
    public int SaveCalls { get; private set; }
    public int ActiveSaveCalls { get; private set; }

    public Task<ScryerGrantReadResult> ReadAsync(ScryerGrantKey key, CancellationToken cancellationToken) =>
        Task.FromResult(Current is not null && SameBinding(Current.Key, key)
            ? new ScryerGrantReadResult(ScryerGrantReadState.Found, Current)
            : ScryerGrantReadResult.Missing);

    public Task<ScryerGrantReadResult> ReadCurrentAsync(string jellyfinUserId, CancellationToken cancellationToken)
    {
        ReadCurrentCalls++;
        return Task.FromResult(Current is not null && Current.Key.JellyfinUserId == jellyfinUserId
            ? new ScryerGrantReadResult(ScryerGrantReadState.Found, Current)
            : ScryerGrantReadResult.Missing);
    }

    public async Task<bool> SaveAsync(ScryerRefreshGrant grant, CancellationToken cancellationToken)
    {
        SaveCalls++;
        if (grant.LinkState == ScryerGrantLinkState.Active) ActiveSaveCalls++;
        Events.Add("save:" + grant.LinkState);
        SaveStarted?.TrySetResult(true);
        if (AllowSave is not null) await AllowSave.Task.ConfigureAwait(false);
        if (SaveException is not null) throw SaveException;
        if (!SaveResult) return false;
        Current = grant;
        return true;
    }

    public Task<bool> QuarantineAsync(ScryerRefreshGrant grant, CancellationToken cancellationToken)
    {
        Events.Add("quarantine:" + grant.LinkState);
        if (!QuarantineResult) return Task.FromResult(false);
        Current = grant;
        return Task.FromResult(true);
    }

    public Task<bool> QuarantineDetachedAsync(ScryerRefreshGrant grant, CancellationToken cancellationToken)
    {
        QuarantineDetachedCalls++;
        Detached.RemoveAll(existing => SameBinding(existing.Key, grant.Key) && existing.RefreshToken == grant.RefreshToken);
        Detached.Add(grant);
        return Task.FromResult(true);
    }

    public Task<IReadOnlyList<ScryerRefreshGrant>> ReadDetachedQuarantinesAsync(string jellyfinUserId, CancellationToken cancellationToken)
    {
        if (ThrowOnReadDetached) throw new IOException("test detached read failure");
        return Task.FromResult<IReadOnlyList<ScryerRefreshGrant>>(Detached.Where(grant => grant.Key.JellyfinUserId == jellyfinUserId).ToArray());
    }

    public Task<bool> DeleteDetachedQuarantineAsync(ScryerRefreshGrant grant, CancellationToken cancellationToken)
    {
        DeleteDetachedCalls++;
        if (!DeleteDetachedResult) return Task.FromResult(false);
        Detached.RemoveAll(existing => SameBinding(existing.Key, grant.Key) && existing.RefreshToken == grant.RefreshToken);
        return Task.FromResult(true);
    }

    public Task<bool> PromotePendingAsync(ScryerRefreshGrant pendingGrant, CancellationToken cancellationToken)
    {
        Events.Add("promote");
        if (!PromotePendingResult) return Task.FromResult(false);
        Current = new ScryerRefreshGrant(
            pendingGrant.Key,
            pendingGrant.RefreshToken,
            DateTimeOffset.UtcNow,
            ScryerGrantLinkState.Active,
            grantedScope: pendingGrant.GrantedScope);
        return Task.FromResult(true);
    }

    public Task<IReadOnlyList<string>> GetPendingUserIdsAsync(int maximumCount, string? afterUserId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());

    public Task<ScryerLinkedGrantCount> GetActiveLinkedGrantCountAsync(int maximumEntries, CancellationToken cancellationToken) =>
        Task.FromResult(new ScryerLinkedGrantCount(0, false));

    public Task<bool> DeleteAsync(ScryerGrantKey key, CancellationToken cancellationToken)
    {
        if (Current is not null && SameBinding(Current.Key, key)) Current = null;
        return Task.FromResult(true);
    }

    public Task<bool> DeleteCurrentAsync(string jellyfinUserId, CancellationToken cancellationToken)
    {
        DeleteCurrentCalls++;
        Events.Add("delete-current");
        if (Current is not null && Current.Key.JellyfinUserId == jellyfinUserId) Current = null;
        return Task.FromResult(true);
    }

    public void ResetOperationCounts()
    {
        ReadCurrentCalls = 0;
        DeleteCurrentCalls = 0;
        QuarantineDetachedCalls = 0;
        DeleteDetachedCalls = 0;
    }

    private static bool SameBinding(ScryerGrantKey left, ScryerGrantKey right) =>
        left.JellyfinUserId == right.JellyfinUserId && left.Authority == right.Authority && left.ClientId == right.ClientId;
}

class ApplicationPathsProxy : DispatchProxy
{
    public string DataPath { get; private set; } = string.Empty;

    public static IApplicationPaths Create(string dataPath)
    {
        var paths = DispatchProxy.Create<IApplicationPaths, ApplicationPathsProxy>();
        ((ApplicationPathsProxy)(object)paths).DataPath = dataPath;
        return paths;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod?.Name == "get_DataPath") return DataPath;
        return targetMethod?.ReturnType.IsValueType == true ? Activator.CreateInstance(targetMethod.ReturnType) : null;
    }
}

sealed class ManualTimeProvider(DateTimeOffset now) : TimeProvider
{
    private DateTimeOffset _now = now;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan amount) => _now = _now.Add(amount);
}

static class Assert
{
    public static void True(bool value, string? message = null)
    {
        if (!value) throw new InvalidOperationException(message ?? "Expected true.");
    }

    public static void False(bool value, string? message = null) => True(!value, message ?? "Expected false.");
    public static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new InvalidOperationException($"Expected '{expected}', got '{actual}'.");
    }

    public static void Contains(string expected, string actual)
    {
        if (!actual.Contains(expected, StringComparison.Ordinal)) throw new InvalidOperationException($"Expected '{actual}' to contain '{expected}'.");
    }

    public static T IsType<T>(object? value) where T : class => value as T ?? throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}

sealed class RecordingLogger : ILogger
{
    public List<(LogLevel Level, string Message)> Entries { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Entries.Add((logLevel, formatter(state, exception)));
}

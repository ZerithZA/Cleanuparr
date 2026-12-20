using System.IO;
using System.Net;
using System.Text;
using Cleanuparr.Domain.Entities.Arr;
using Cleanuparr.Domain.Entities.Arr.ManualImport;
using Cleanuparr.Domain.Entities.Arr.Queue;
using Cleanuparr.Domain.Entities.Sonarr;
using Cleanuparr.Domain.Enums;
using Cleanuparr.Infrastructure.Features.Arr;
using Cleanuparr.Infrastructure.Features.Context;
using Cleanuparr.Infrastructure.Features.ItemStriker;
using Cleanuparr.Infrastructure.Features.Ollama;
using Cleanuparr.Infrastructure.Interceptors;
using Cleanuparr.Infrastructure.Tests.TestHelpers;
using Cleanuparr.Persistence.Models.Configuration.Arr;
using Cleanuparr.Persistence.Models.Configuration.QueueCleaner;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Cleanuparr.Infrastructure.Tests.Features.Arr;

public class SonarrClientTests
{
    private readonly ILogger<SonarrClient> _logger;
    private readonly IStriker _striker;
    private readonly IDryRunInterceptor _dryRunInterceptor;
    private readonly IOllamaClient _ollamaClient;
    private readonly IAiImportBudget _aiImportBudget;
    private readonly IMemoryCache _cache;
    private readonly FakeHttpMessageHandler _httpMessageHandler;
    private readonly SonarrClient _client;
    private readonly ArrInstance _arrInstance;

    public SonarrClientTests()
    {
        var logger = _logger = Substitute.For<ILogger<SonarrClient>>();
        _striker = Substitute.For<IStriker>();
        _dryRunInterceptor = Substitute.For<IDryRunInterceptor>();
        _ollamaClient = Substitute.For<IOllamaClient>();
        _aiImportBudget = Substitute.For<IAiImportBudget>();
        _cache = new MemoryCache(new MemoryCacheOptions());
        _httpMessageHandler = new FakeHttpMessageHandler();

        var httpClient = new HttpClient(_httpMessageHandler);
        var httpClientFactory = Substitute.For<IHttpClientFactory>();
        httpClientFactory.CreateClient(Arg.Any<string>()).Returns(httpClient);

        _client = new SonarrClient(logger, httpClientFactory, _striker, _dryRunInterceptor, _ollamaClient, _aiImportBudget, _cache);
        _arrInstance = new ArrInstance
        {
            Name = "sonarr",
            ArrConfig = new ArrConfig { Type = InstanceType.Sonarr },
            Url = new Uri("http://localhost:8989/"),
            ApiKey = "api-key",
        };

        _dryRunInterceptor.IsDryRunEnabled().Returns(false);
        _dryRunInterceptor
            .InterceptAsync<HttpResponseMessage>(Arg.Any<Func<Task<HttpResponseMessage>>>(), Arg.Any<string?>())
            .Returns(async ci =>
            {
                Func<Task<HttpResponseMessage>> action = ci.Arg<Func<Task<HttpResponseMessage>>>();
                return await action();
            });

        // Default: budget allows Ollama calls.
        _aiImportBudget.CanCallOllama().Returns(true);
    }

    #region Queue URL overrides (via GetQueueItemsAsync / DeleteQueueItemAsync / HealthCheckAsync)

    [Fact]
    public async Task GetQueueItemsAsync_BuildsSonarrSpecificQuery()
    {
        // Arrange
        _httpMessageHandler.SetupResponse((_, _) => Task.FromResult(JsonResponse(
            new QueueListResponse { TotalRecords = 0, Records = Array.Empty<QueueRecord>() })));

        // Act
        await _client.GetQueueItemsAsync(_arrInstance, 1);

        // Assert
        var request = _httpMessageHandler.CapturedRequests.ShouldHaveSingleItem();
        request.RequestUri!.AbsolutePath.ShouldBe("/api/v3/queue");
        request.RequestUri.Query.ShouldBe("?page=1&pageSize=200&includeUnknownSeriesItems=true&includeSeries=true&includeEpisode=true");
    }

    [Fact]
    public async Task DeleteQueueItemAsync_UsesV3QueuePath()
    {
        // Arrange
        _httpMessageHandler.SetupResponse(HttpStatusCode.OK);

        // Act
        await _client.DeleteQueueItemAsync(_arrInstance, BuildRecord(123), removeFromClient: true, changeCategory: false, DeleteReason.FailedImport);

        // Assert
        var request = _httpMessageHandler.CapturedRequests.ShouldHaveSingleItem();
        request.RequestUri!.AbsolutePath.ShouldBe("/api/v3/queue/123");
    }

    [Fact]
    public async Task HealthCheckAsync_UsesV3SystemStatus()
    {
        // Arrange
        _httpMessageHandler.SetupResponse(HttpStatusCode.OK);

        // Act
        await _client.HealthCheckAsync(_arrInstance);

        // Assert
        var request = _httpMessageHandler.CapturedRequests.ShouldHaveSingleItem();
        request.RequestUri!.AbsolutePath.ShouldBe("/api/v3/system/status");
    }

    #endregion

    #region HasContentId

    [Fact]
    public void HasContentId_BothSeriesAndEpisodeSet_ReturnsTrue()
    {
        var record = new QueueRecord { Id = 1, Title = "t", DownloadId = "h", Protocol = "torrent", SeriesId = 5, EpisodeId = 9 };
        _client.HasContentId(record).ShouldBeTrue();
    }

    [Fact]
    public void HasContentId_SeriesIdZero_ReturnsFalse()
    {
        var record = new QueueRecord { Id = 1, Title = "t", DownloadId = "h", Protocol = "torrent", SeriesId = 0, EpisodeId = 9 };
        _client.HasContentId(record).ShouldBeFalse();
    }

    [Fact]
    public void HasContentId_EpisodeIdZero_ReturnsFalse()
    {
        var record = new QueueRecord { Id = 1, Title = "t", DownloadId = "h", Protocol = "torrent", SeriesId = 5, EpisodeId = 0 };
        _client.HasContentId(record).ShouldBeFalse();
    }

    #endregion

    #region IsUpgrade

    [Fact]
    public void IsUpgrade_SingleRecordWithFile_ReturnsTrue()
    {
        var record = new QueueRecord { Episode = new QueueEpisode { HasFile = true } };
        _client.IsUpgrade([record]).ShouldBe(true);
    }

    [Fact]
    public void IsUpgrade_SingleRecordWithoutFile_ReturnsFalse()
    {
        var record = new QueueRecord { Episode = new QueueEpisode { HasFile = false } };
        _client.IsUpgrade([record]).ShouldBe(false);
    }

    [Fact]
    public void IsUpgrade_SeasonPackWithOneMissingEpisode_ReturnsNull()
    {
        var withFile = new QueueRecord { Episode = new QueueEpisode { HasFile = true } };
        var withoutFile = new QueueRecord { Episode = new QueueEpisode { HasFile = false } };
        _client.IsUpgrade([withFile, withoutFile]).ShouldBeNull();
    }

    [Fact]
    public void IsUpgrade_SeasonPackWithNoFiles_ReturnsFalse()
    {
        var first = new QueueRecord { Episode = new QueueEpisode { HasFile = false } };
        var second = new QueueRecord { Episode = new QueueEpisode { HasFile = false } };
        _client.IsUpgrade([first, second]).ShouldBe(false);
    }

    [Fact]
    public void IsUpgrade_RecordMissingEpisode_ReturnsFalse()
    {
        var record = new QueueRecord { Episode = null };
        _client.IsUpgrade([record]).ShouldBe(false);
    }

    [Fact]
    public void IsUpgrade_NoRecords_ReturnsNull()
    {
        _client.IsUpgrade([]).ShouldBeNull();
    }

    #endregion

    #region SearchItemsAsync

    [Fact]
    public async Task SearchItemsAsync_NullItems_ReturnsEmpty()
    {
        // Act
        var ids = await _client.SearchItemsAsync(_arrInstance, null);

        // Assert
        ids.ShouldBeEmpty();
        _httpMessageHandler.CapturedRequests.ShouldBeEmpty();
    }

    [Fact]
    public async Task SearchItemsAsync_EmptyItems_ReturnsEmpty()
    {
        // Act
        var ids = await _client.SearchItemsAsync(_arrInstance, new HashSet<SearchItem>());

        // Assert
        ids.ShouldBeEmpty();
        _httpMessageHandler.CapturedRequests.ShouldBeEmpty();
    }

    [Fact]
    public async Task SearchItemsAsync_SeriesSearch_PostsSeriesCommandToCommandEndpoint()
    {
        // Arrange
        RouteResponses(commandIdForPost: 42);
        var items = new HashSet<SearchItem>
        {
            new SeriesSearchItem { Id = 100, SeriesId = 100, SearchType = SeriesSearchType.Series },
        };

        // Act
        var ids = await _client.SearchItemsAsync(_arrInstance, items);

        // Assert
        ids.ShouldBe(new long[] { 42 });
        var post = _httpMessageHandler.CapturedRequests.First(r => r.Method == HttpMethod.Post);
        post.RequestUri!.AbsolutePath.ShouldBe("/api/v3/command");
        var body = _httpMessageHandler.CapturedRequestBodies[_httpMessageHandler.CapturedRequests.IndexOf(post)];
        body.ShouldNotBeNull();
        body!.ShouldContain("\"name\":\"SeriesSearch\"", Case.Insensitive);
        body!.ShouldContain("\"seriesId\":100", Case.Insensitive);
    }

    [Fact]
    public async Task SearchItemsAsync_SeasonSearch_PostsSeasonCommandWithSeriesAndSeason()
    {
        // Arrange
        RouteResponses(commandIdForPost: 7);
        var items = new HashSet<SearchItem>
        {
            new SeriesSearchItem { Id = 3, SeriesId = 100, SearchType = SeriesSearchType.Season },
        };

        // Act
        var ids = await _client.SearchItemsAsync(_arrInstance, items);

        // Assert
        ids.ShouldBe(new long[] { 7 });
        var post = _httpMessageHandler.CapturedRequests.First(r => r.Method == HttpMethod.Post);
        var body = _httpMessageHandler.CapturedRequestBodies[_httpMessageHandler.CapturedRequests.IndexOf(post)];
        body.ShouldNotBeNull();
        body!.ShouldContain("\"name\":\"SeasonSearch\"", Case.Insensitive);
        body!.ShouldContain("\"seriesId\":100", Case.Insensitive);
        body!.ShouldContain("\"seasonNumber\":3", Case.Insensitive);
    }

    [Fact]
    public async Task SearchItemsAsync_MultipleEpisodes_BundlesIntoSingleCommand()
    {
        // Arrange
        RouteResponses(commandIdForPost: 99);
        var items = new HashSet<SearchItem>
        {
            new SeriesSearchItem { Id = 1, SeriesId = 10, SearchType = SeriesSearchType.Episode },
            new SeriesSearchItem { Id = 2, SeriesId = 10, SearchType = SeriesSearchType.Episode },
            new SeriesSearchItem { Id = 3, SeriesId = 10, SearchType = SeriesSearchType.Episode },
        };

        // Act
        var ids = await _client.SearchItemsAsync(_arrInstance, items);

        // Assert
        ids.ShouldBe(new long[] { 99 });
        var posts = _httpMessageHandler.CapturedRequests.Where(r => r.Method == HttpMethod.Post).ToList();
        posts.Count.ShouldBe(1);
        var bodyIndex = _httpMessageHandler.CapturedRequests.IndexOf(posts[0]);
        var body = _httpMessageHandler.CapturedRequestBodies[bodyIndex];
        body.ShouldNotBeNull();
        body!.ShouldContain("\"name\":\"EpisodeSearch\"", Case.Insensitive);
        body!.ShouldContain("\"episodeIds\":[1,2,3]", Case.Insensitive);
    }

    [Fact]
    public async Task SearchItemsAsync_SeriesThenEpisode_PostsBothCommands()
    {
        // Arrange
        RouteResponses(commandIdForPost: 11);
        var items = new HashSet<SearchItem>
        {
            new SeriesSearchItem { Id = 10, SeriesId = 10, SearchType = SeriesSearchType.Series },
            new SeriesSearchItem { Id = 1, SeriesId = 10, SearchType = SeriesSearchType.Episode },
        };

        // Act
        var ids = await _client.SearchItemsAsync(_arrInstance, items);

        // Assert
        ids.ShouldBe(new long[] { 11, 11 });
        var posts = _httpMessageHandler.CapturedRequests.Where(r => r.Method == HttpMethod.Post).ToList();
        posts.Count.ShouldBe(2);
        var bodies = posts
            .Select(p => _httpMessageHandler.CapturedRequestBodies[_httpMessageHandler.CapturedRequests.IndexOf(p)])
            .ToList();
        bodies.ShouldContain(b => b != null && b.Contains("\"name\":\"SeriesSearch\"", StringComparison.OrdinalIgnoreCase) && !b.Contains("episodeIds", StringComparison.OrdinalIgnoreCase));
        bodies.ShouldContain(b => b != null && b.Contains("\"name\":\"EpisodeSearch\"", StringComparison.OrdinalIgnoreCase) && b.Contains("\"episodeIds\":[1]", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SearchItemsAsync_EpisodesAroundOtherTypes_BundlesEpisodesIntoSingleCommand()
    {
        // Arrange
        RouteResponses(commandIdForPost: 33);
        var items = new HashSet<SearchItem>
        {
            new SeriesSearchItem { Id = 1, SeriesId = 10, SearchType = SeriesSearchType.Episode },
            new SeriesSearchItem { Id = 4, SeriesId = 10, SearchType = SeriesSearchType.Season },
            new SeriesSearchItem { Id = 2, SeriesId = 10, SearchType = SeriesSearchType.Episode },
        };

        // Act
        await _client.SearchItemsAsync(_arrInstance, items);

        // Assert
        var posts = _httpMessageHandler.CapturedRequests.Where(r => r.Method == HttpMethod.Post).ToList();
        posts.Count.ShouldBe(2);
        var episodeBody = posts
            .Select(p => _httpMessageHandler.CapturedRequestBodies[_httpMessageHandler.CapturedRequests.IndexOf(p)])
            .Single(b => b != null && b.Contains("\"name\":\"EpisodeSearch\"", StringComparison.OrdinalIgnoreCase));
        episodeBody!.ShouldContain("\"episodeIds\":[1,2]", Case.Insensitive);
    }

    [Fact]
    public async Task SearchItemsAsync_EpisodesAcrossSeries_ResolvesLogContextAndPostsCommand()
    {
        // Arrange
        RouteResponses(
            commandIdForPost: 5,
            episodes: new[]
            {
                new { id = 1, seriesId = 10, seasonNumber = 1, episodeNumber = 2 },
                new { id = 2, seriesId = 10, seasonNumber = 1, episodeNumber = 1 },
            },
            series: new { id = 10, title = "Show" });
        var items = new HashSet<SearchItem>
        {
            new SeriesSearchItem { Id = 1, SeriesId = 10, SearchType = SeriesSearchType.Episode },
            new SeriesSearchItem { Id = 2, SeriesId = 10, SearchType = SeriesSearchType.Episode },
        };

        // Act
        var ids = await _client.SearchItemsAsync(_arrInstance, items);

        // Assert
        ids.ShouldBe(new long[] { 5 });
        _httpMessageHandler.CapturedRequests.ShouldContain(r => r.RequestUri!.AbsolutePath == "/api/v3/series/10");
        PostedBody().ShouldContain("\"episodeIds\":[1,2]", Case.Insensitive);
    }

    [Fact]
    public async Task SearchItemsAsync_EpisodeSeriesLookupReturnsNull_StillPostsCommand()
    {
        // Arrange
        RouteResponses(
            commandIdForPost: 6,
            episodes: new[] { new { id = 1, seriesId = 10, seasonNumber = 1, episodeNumber = 1 } });
        var items = new HashSet<SearchItem>
        {
            new SeriesSearchItem { Id = 1, SeriesId = 10, SearchType = SeriesSearchType.Episode },
        };

        // Act
        var ids = await _client.SearchItemsAsync(_arrInstance, items);

        // Assert
        ids.ShouldBe(new long[] { 6 });
        PostedBody().ShouldContain("\"episodeIds\":[1]", Case.Insensitive);
    }

    [Fact]
    public async Task SearchItemsAsync_EpisodeLookupFails_StillPostsCommand()
    {
        // Arrange
        RouteResponses(commandIdForPost: 8, episodesStatus: HttpStatusCode.InternalServerError);
        var items = new HashSet<SearchItem>
        {
            new SeriesSearchItem { Id = 1, SeriesId = 10, SearchType = SeriesSearchType.Episode },
        };

        // Act
        var ids = await _client.SearchItemsAsync(_arrInstance, items);

        // Assert
        ids.ShouldBe(new long[] { 8 });
        PostedBody().ShouldContain("\"episodeIds\":[1]", Case.Insensitive);
    }

    [Fact]
    public async Task SearchItemsAsync_SeasonSearchWithKnownSeries_PostsCommand()
    {
        // Arrange
        RouteResponses(commandIdForPost: 9, series: new { id = 100, title = "Show" });
        var items = new HashSet<SearchItem>
        {
            new SeriesSearchItem { Id = 3, SeriesId = 100, SearchType = SeriesSearchType.Season },
        };

        // Act
        var ids = await _client.SearchItemsAsync(_arrInstance, items);

        // Assert
        ids.ShouldBe(new long[] { 9 });
        _httpMessageHandler.CapturedRequests.ShouldContain(r => r.RequestUri!.AbsolutePath == "/api/v3/series/100");
        PostedBody().ShouldContain("\"seasonNumber\":3", Case.Insensitive);
    }

    [Fact]
    public async Task SearchItemsAsync_SeriesSearchWithKnownSeries_PostsCommand()
    {
        // Arrange
        RouteResponses(commandIdForPost: 12, series: new { id = 100, title = "Show" });
        var items = new HashSet<SearchItem>
        {
            new SeriesSearchItem { Id = 100, SeriesId = 100, SearchType = SeriesSearchType.Series },
        };

        // Act
        var ids = await _client.SearchItemsAsync(_arrInstance, items);

        // Assert
        ids.ShouldBe(new long[] { 12 });
        _httpMessageHandler.CapturedRequests.ShouldContain(r => r.RequestUri!.AbsolutePath == "/api/v3/series/100");
        PostedBody().ShouldContain("\"name\":\"SeriesSearch\"", Case.Insensitive);
    }

    [Fact]
    public async Task SearchItemsAsync_SeasonAndSeries_PostsBothWithoutEpisodeIds()
    {
        // Arrange
        RouteResponses(commandIdForPost: 13);
        var items = new HashSet<SearchItem>
        {
            new SeriesSearchItem { Id = 2, SeriesId = 10, SearchType = SeriesSearchType.Season },
            new SeriesSearchItem { Id = 20, SeriesId = 20, SearchType = SeriesSearchType.Series },
        };

        // Act
        var ids = await _client.SearchItemsAsync(_arrInstance, items);

        // Assert
        ids.ShouldBe(new long[] { 13, 13 });
        List<string> bodies = PostedBodies();
        bodies.Count.ShouldBe(2);
        bodies.ShouldAllBe(body => !body.Contains("episodeIds", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SearchItemsAsync_DryRun_ReturnsEmptyAndDoesNotPost()
    {
        // Arrange — interceptor returns null on dry run
        _dryRunInterceptor
            .InterceptAsync<HttpResponseMessage>(Arg.Any<Func<Task<HttpResponseMessage>>>(), Arg.Any<string?>())
            .Returns((HttpResponseMessage?)null);
        // Set up GETs that ComputeCommandLogContext might fire (series lookup)
        _httpMessageHandler.SetupResponse((req, _) => Task.FromResult(JsonNullResponse()));

        var items = new HashSet<SearchItem>
        {
            new SeriesSearchItem { Id = 5, SeriesId = 5, SearchType = SeriesSearchType.Series },
        };

        // Act
        var ids = await _client.SearchItemsAsync(_arrInstance, items);

        // Assert
        ids.ShouldBeEmpty();
        _httpMessageHandler.CapturedRequests.ShouldNotContain(r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task SearchItemsAsync_ServerErrorOnPost_ThrowsAndLogsError()
    {
        // Arrange — interceptor passes through; GET log-context lookups return null body; POST 500
        _httpMessageHandler.SetupResponse((req, _) =>
        {
            if (req.Method == HttpMethod.Post)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            }
            return Task.FromResult(JsonNullResponse());
        });

        var items = new HashSet<SearchItem>
        {
            new SeriesSearchItem { Id = 5, SeriesId = 5, SearchType = SeriesSearchType.Series },
        };

        // Act / Assert
        await Should.ThrowAsync<HttpRequestException>(() => _client.SearchItemsAsync(_arrInstance, items));
    }

    #endregion

    #region StreamAllSeriesAsync / GetAllTagsAsync / GetEpisodes / EpisodeFiles / QualityProfiles / Scores

    [Fact]
    public async Task StreamAllSeriesAsync_BuildsCorrectUriAndDeserializesList()
    {
        // Arrange
        _httpMessageHandler.SetupResponse((_, _) => Task.FromResult(JsonResponse(new[]
        {
            new SearchableSeries { Id = 1, Title = "Show", QualityProfileId = 2, Tags = new List<long>() },
        })));

        // Act
        List<SearchableSeries> result = [];
        await foreach (SearchableSeries series in _client.StreamAllSeriesAsync(_arrInstance))
        {
            result.Add(series);
        }

        // Assert
        result.Count.ShouldBe(1);
        result[0].Title.ShouldBe("Show");
        var request = _httpMessageHandler.CapturedRequests.ShouldHaveSingleItem();
        request.RequestUri!.AbsolutePath.ShouldBe("/api/v3/series");
        request.Headers.GetValues("x-api-key").ShouldHaveSingleItem().ShouldBe("api-key");
    }

    [Fact]
    public async Task StreamAllSeriesAsync_ReadsSeasonStatistics()
    {
        // Arrange
        const string body = """
            [
              {
                "id": 1,
                "title": "Show",
                "seasons": [
                  {
                    "seasonNumber": 1,
                    "monitored": true,
                    "statistics": { "episodeCount": 10, "episodeFileCount": 8, "totalEpisodeCount": 10 }
                  },
                  {
                    "seasonNumber": 2,
                    "monitored": false,
                    "statistics": { "nextAiring": "2026-11-01T20:00:00Z", "episodeCount": 3, "episodeFileCount": 1, "totalEpisodeCount": 12 }
                  }
                ]
              }
            ]
            """;
        _httpMessageHandler.SetupResponse((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        }));

        // Act
        List<SearchableSeries> result = [];
        await foreach (SearchableSeries series in _client.StreamAllSeriesAsync(_arrInstance))
        {
            result.Add(series);
        }

        // Assert
        List<SeriesSeason> seasons = result.ShouldHaveSingleItem().Seasons;
        seasons.Count.ShouldBe(2);
        seasons[0].SeasonNumber.ShouldBe(1);
        seasons[0].Monitored.ShouldBeTrue();
        seasons[0].Statistics!.EpisodeCount.ShouldBe(10);
        seasons[0].Statistics!.EpisodeFileCount.ShouldBe(8);
        seasons[0].Statistics!.TotalEpisodeCount.ShouldBe(10);
        seasons[0].Statistics!.NextAiring.ShouldBeNull();
        seasons[1].SeasonNumber.ShouldBe(2);
        seasons[1].Monitored.ShouldBeFalse();
        seasons[1].Statistics!.EpisodeCount.ShouldBe(3);
        seasons[1].Statistics!.NextAiring.ShouldBe(new DateTimeOffset(2026, 11, 1, 20, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public async Task StreamAllSeriesAsync_NullBody_ReturnsEmpty()
    {
        // Arrange
        _httpMessageHandler.SetupResponse((_, _) => Task.FromResult(JsonNullResponse()));

        // Act
        List<SearchableSeries> result = [];
        await foreach (SearchableSeries series in _client.StreamAllSeriesAsync(_arrInstance))
        {
            result.Add(series);
        }

        // Assert
        result.ShouldBeEmpty();
    }

    [Fact]
    public async Task GetAllTagsAsync_DeserializesListAndUsesV3Path()
    {
        // Arrange
        _httpMessageHandler.SetupResponse((_, _) => Task.FromResult(JsonResponse(new[]
        {
            new Tag { Id = 1, Label = "Anime" },
            new Tag { Id = 2, Label = "HD" },
        })));

        // Act
        var tags = await _client.GetAllTagsAsync(_arrInstance);

        // Assert
        tags.Count.ShouldBe(2);
        var request = _httpMessageHandler.CapturedRequests.ShouldHaveSingleItem();
        request.RequestUri!.AbsolutePath.ShouldBe("/api/v3/tag");
    }

    [Fact]
    public async Task GetEpisodesAsync_BuildsSeriesIdQuery()
    {
        // Arrange
        _httpMessageHandler.SetupResponse((_, _) => Task.FromResult(JsonResponse(Array.Empty<SearchableEpisode>())));

        // Act
        await _client.GetEpisodesAsync(_arrInstance, seriesId: 42);

        // Assert
        var request = _httpMessageHandler.CapturedRequests.ShouldHaveSingleItem();
        request.RequestUri!.AbsolutePath.ShouldBe("/api/v3/episode");
        request.RequestUri.Query.ShouldBe("?seriesId=42");
    }

    [Fact]
    public async Task GetEpisodeFilesAsync_BuildsSeriesIdQuery()
    {
        // Arrange
        _httpMessageHandler.SetupResponse((_, _) => Task.FromResult(JsonResponse(Array.Empty<ArrEpisodeFile>())));

        // Act
        await _client.GetEpisodeFilesAsync(_arrInstance, seriesId: 7);

        // Assert
        var request = _httpMessageHandler.CapturedRequests.ShouldHaveSingleItem();
        request.RequestUri!.AbsolutePath.ShouldBe("/api/v3/episodefile");
        request.RequestUri.Query.ShouldBe("?seriesId=7");
    }

    [Fact]
    public async Task GetQualityProfilesAsync_DeserializesList()
    {
        // Arrange
        _httpMessageHandler.SetupResponse((_, _) => Task.FromResult(JsonResponse(new[]
        {
            new ArrQualityProfile { Id = 1, Name = "HD", CutoffFormatScore = 100 },
        })));

        // Act
        var profiles = await _client.GetQualityProfilesAsync(_arrInstance);

        // Assert
        profiles.Count.ShouldBe(1);
        var request = _httpMessageHandler.CapturedRequests.ShouldHaveSingleItem();
        request.RequestUri!.AbsolutePath.ShouldBe("/api/v3/qualityprofile");
    }

    [Fact]
    public async Task GetEpisodeFileScoresAsync_EmptyList_MakesNoRequests()
    {
        // Act
        var scores = await _client.GetEpisodeFileScoresAsync(_arrInstance, new List<long>());

        // Assert
        scores.ShouldBeEmpty();
        _httpMessageHandler.CapturedRequests.ShouldBeEmpty();
    }

    [Fact]
    public async Task GetEpisodeFileScoresAsync_OverHundred_BatchesIntoMultipleRequests()
    {
        // Arrange — 150 ids should produce 2 batches (100 + 50)
        var ids = Enumerable.Range(1, 150).Select(i => (long)i).ToList();
        _httpMessageHandler.SetupResponse((_, _) => Task.FromResult(JsonResponse(Array.Empty<MediaFileScore>())));

        // Act
        await _client.GetEpisodeFileScoresAsync(_arrInstance, ids);

        // Assert
        _httpMessageHandler.CapturedRequests.Count.ShouldBe(2);
        _httpMessageHandler.CapturedRequests.ShouldAllBe(r => r.RequestUri!.AbsolutePath == "/api/v3/episodefile");
    }

    [Fact]
    public async Task GetEpisodeFileScoresAsync_MergesScoresFromResponses()
    {
        // Arrange
        _httpMessageHandler.SetupResponse((_, _) => Task.FromResult(JsonResponse(new[]
        {
            new MediaFileScore { Id = 1, CustomFormatScore = 50 },
            new MediaFileScore { Id = 2, CustomFormatScore = -30 },
        })));

        // Act
        var scores = await _client.GetEpisodeFileScoresAsync(_arrInstance, new List<long> { 1, 2 });

        // Assert
        scores.Count.ShouldBe(2);
        scores[1].ShouldBe(50);
        scores[2].ShouldBe(-30);
    }

    #endregion

    #region Helpers

    private void RouteResponses(
        long commandIdForPost,
        object? episodes = null,
        object? series = null,
        HttpStatusCode? episodesStatus = null)
    {
        _httpMessageHandler.SetupResponse((req, _) =>
        {
            string path = req.RequestUri!.AbsolutePath;

            if (req.Method == HttpMethod.Post && path.EndsWith("/command"))
            {
                return Task.FromResult(JsonResponse(new { id = commandIdForPost }));
            }

            if (path.EndsWith("/episode") && episodesStatus is not null)
            {
                return Task.FromResult(new HttpResponseMessage(episodesStatus.Value));
            }

            if (path.EndsWith("/episode") && episodes is not null)
            {
                return Task.FromResult(JsonResponse(episodes));
            }

            if (path.Contains("/series/") && series is not null)
            {
                return Task.FromResult(JsonResponse(series));
            }

            // Unrouted log-context GETs return null so log context bails out
            return Task.FromResult(JsonNullResponse());
        });
    }

    private List<string> PostedBodies() => _httpMessageHandler.CapturedRequests
        .Select((request, index) => (request, body: _httpMessageHandler.CapturedRequestBodies[index]))
        .Where(pair => pair.request.Method == HttpMethod.Post)
        .Select(pair => pair.body!)
        .ToList();

    private string PostedBody() => PostedBodies().Single();

    private static QueueRecord BuildRecord(long id) => new()
    {
        Id = id,
        Title = $"item-{id}",
        DownloadId = id.ToString(),
        Protocol = "torrent",
    };

    #region Force import

    [Fact]
    public async Task GetManualImportCandidatesAsync_KeepsTheDownloadIdCasing()
    {
        // Arrange: the arr matches the download id exactly, so a lowercased one finds nothing
        _httpMessageHandler.SetupResponse((_, _) => Task.FromResult(JsonResponse(
            new[] { new { path = "/downloads/file.mkv" } })));

        // Act
        await _client.GetManualImportCandidatesAsync(_arrInstance, "A1CF56E76FCD1CC7");

        // Assert
        HttpRequestMessage request = _httpMessageHandler.CapturedRequests.ShouldHaveSingleItem();
        request.Method.ShouldBe(HttpMethod.Get);
        request.RequestUri!.AbsolutePath.ShouldBe("/api/v3/manualimport");
        request.RequestUri.Query.ShouldBe("?downloadId=A1CF56E76FCD1CC7&filterExistingFiles=true");
        request.Headers.GetValues("x-api-key").ShouldHaveSingleItem().ShouldBe("api-key");
    }

    [Fact]
    public async Task GetManualImportCandidatesAsync_ReadsTheCandidateTheArrSent()
    {
        // Arrange
        const string body = """
            [
              {
                "path": "/downloads/show.mkv",
                "relativePath": "show.mkv",
                "folderName": null,
                "downloadId": "HASH",
                "indexerFlags": 0,
                "releaseType": "singleEpisode",
                "quality": { "quality": { "id": 3 } },
                "languages": [ { "id": 1 } ],
                "series": { "id": 7 },
                "episodes": [ { "id": 9 } ],
                "rejections": [ { "reason": "Unable to determine if file is a sample", "type": "permanent" } ]
              }
            ]
            """;
        _httpMessageHandler.SetupResponse((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        }));

        // Act
        List<ManualImportCandidate> candidates = await _client.GetManualImportCandidatesAsync(_arrInstance, "HASH");

        // Assert
        ManualImportCandidate candidate = candidates.ShouldHaveSingleItem();
        candidate.Path.ShouldBe("/downloads/show.mkv");
        candidate.FolderName.ShouldBeNull();
        candidate.Series!.Id.ShouldBe(7);
        candidate.Episodes!.ShouldHaveSingleItem().Id.ShouldBe(9);
        candidate.Rejections!.ShouldHaveSingleItem().Reason.ShouldBe("Unable to determine if file is a sample");
        candidate.ReleaseType.ShouldBe("singleEpisode");
    }

    [Fact]
    public async Task ForceImportAsync_PostsTheManualImportCommand()
    {
        // Arrange
        _httpMessageHandler.SetupResponse(HttpStatusCode.OK);
        List<ManualImportFile> files =
        [
            new()
            {
                Path = "/downloads/show.mkv",
                SeriesId = 7,
                EpisodeIds = [9],
                DownloadId = "HASH",
                ReleaseType = "singleEpisode",
            },
        ];

        // Act
        bool sent = await _client.ForceImportAsync(_arrInstance, files);

        // Assert
        sent.ShouldBeTrue();
        HttpRequestMessage request = _httpMessageHandler.CapturedRequests.ShouldHaveSingleItem();
        request.Method.ShouldBe(HttpMethod.Post);
        request.RequestUri!.AbsolutePath.ShouldBe("/api/v3/command");

        string body = _httpMessageHandler.CapturedRequestBodies.ShouldHaveSingleItem()!;
        using JsonDocument document = JsonDocument.Parse(body);
        JsonElement root = document.RootElement;
        root.GetProperty("Name").GetString().ShouldBe("ManualImport");
        root.GetProperty("ImportMode").GetString().ShouldBe("auto");

        JsonElement file = root.GetProperty("Files").EnumerateArray().ShouldHaveSingleItem();
        file.GetProperty("Path").GetString().ShouldBe("/downloads/show.mkv");
        file.GetProperty("SeriesId").GetInt64().ShouldBe(7);
        file.GetProperty("EpisodeIds").EnumerateArray().ShouldHaveSingleItem().GetInt64().ShouldBe(9);
        file.TryGetProperty("MovieId", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task ForceImportAsync_DryRun_SendsNothing()
    {
        // Arrange
        _dryRunInterceptor
            .InterceptAsync<HttpResponseMessage>(Arg.Any<Func<Task<HttpResponseMessage>>>(), Arg.Any<string?>())
            .Returns(Task.FromResult<HttpResponseMessage?>(null));

        // Act
        bool sent = await _client.ForceImportAsync(_arrInstance, [new ManualImportFile { Path = "/downloads/show.mkv" }]);

        // Assert
        sent.ShouldBeFalse();
        _httpMessageHandler.CapturedRequests.ShouldBeEmpty();
    }

    [Fact]
    public void MapCandidate_SeriesMatches_BuildsTheSeriesPayload()
    {
        // Arrange
        QueueRecord record = new() { SeriesId = 7, EpisodeId = 9, DownloadId = "HASH", Title = "show" };
        ManualImportCandidate candidate = new()
        {
            Path = "/downloads/show.mkv",
            DownloadId = "HASH",
            IndexerFlags = 2,
            Series = new ManualImportRef { Id = 7 },
            Episodes = [new ManualImportRef { Id = 9 }, new ManualImportRef { Id = 10 }],
        };

        // Act
        ManualImportFile? file = _client.MapCandidate(record, candidate);

        // Assert
        file.ShouldNotBeNull();
        file.SeriesId.ShouldBe(7);
        file.EpisodeIds.ShouldBe([9, 10]);
        file.MovieId.ShouldBeNull();
        file.IndexerFlags.ShouldBe(2);
        file.ReleaseType.ShouldBe("singleEpisode");
    }

    [Fact]
    public void MapCandidate_OtherSeries_ReturnsNull()
    {
        // Arrange
        QueueRecord record = new() { SeriesId = 7, DownloadId = "HASH", Title = "show" };
        ManualImportCandidate candidate = new()
        {
            Series = new ManualImportRef { Id = 8 },
            Episodes = [new ManualImportRef { Id = 9 }],
        };

        // Act, Assert
        _client.MapCandidate(record, candidate).ShouldBeNull();
    }

    [Fact]
    public void MapCandidate_TheArrSentNoSeries_ReturnsNull()
    {
        // Arrange
        QueueRecord record = new() { SeriesId = 7, DownloadId = "HASH", Title = "show" };
        ManualImportCandidate candidate = new() { Episodes = [new ManualImportRef { Id = 9 }] };

        // Act, Assert
        _client.MapCandidate(record, candidate).ShouldBeNull();
    }

    [Fact]
    public void MapCandidate_TheArrSentNoEpisodeList_ReturnsNull()
    {
        // Arrange
        QueueRecord record = new() { SeriesId = 7, DownloadId = "HASH", Title = "show" };
        ManualImportCandidate candidate = new() { Series = new ManualImportRef { Id = 7 } };

        // Act, Assert
        _client.MapCandidate(record, candidate).ShouldBeNull();
    }

    [Fact]
    public void MapCandidate_NoEpisode_ReturnsNull()
    {
        // Arrange
        QueueRecord record = new() { SeriesId = 7, DownloadId = "HASH", Title = "show" };
        ManualImportCandidate candidate = new() { Series = new ManualImportRef { Id = 7 }, Episodes = [] };

        // Act, Assert
        _client.MapCandidate(record, candidate).ShouldBeNull();
    }

    [Fact]
    public void SupportsForceImport_IsTrue()
    {
        _client.SupportsForceImport.ShouldBeTrue();
    }

    #endregion

    #region GetRecentlyGrabbedEpisodesAsync

    [Fact]
    public async Task GetRecentlyGrabbedEpisodesAsync_BuildsExpectedUri()
    {
        // Arrange
        _httpMessageHandler.SetupResponse((_, _) => Task.FromResult(JsonResponse(Array.Empty<object>())));
        DateTimeOffset since = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        // Act
        await _client.GetRecentlyGrabbedEpisodesAsync(_arrInstance, since);

        // Assert
        HttpRequestMessage request = _httpMessageHandler.CapturedRequests.ShouldHaveSingleItem();
        request.RequestUri!.AbsolutePath.ShouldBe("/api/v3/history/since");
        request.RequestUri.Query.ShouldBe("?date=2026-01-01T00%3A00%3A00.0000000Z&eventType=1&includeEpisode=true");
    }

    [Fact]
    public async Task GetRecentlyGrabbedEpisodesAsync_DropsRowsWithoutSeriesOrEpisode()
    {
        // Arrange
        const string body = """
        [
            { "seriesId": 10, "episodeId": 100, "episode": { "seasonNumber": 1 } },
            { "seriesId": 0, "episode": { "seasonNumber": 2 } },
            { "seriesId": 11, "episode": null }
        ]
        """;
        _httpMessageHandler.SetupResponse((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        }));

        // Act
        HashSet<(long SeriesId, long SeasonNumber, long EpisodeId)> episodes = await _client.GetRecentlyGrabbedEpisodesAsync(_arrInstance, DateTimeOffset.UtcNow);

        // Assert
        episodes.ShouldBe([(10L, 1L, 100L)]);
    }

    [Fact]
    public async Task GetRecentlyGrabbedEpisodesAsync_NullBody_ReturnsEmpty()
    {
        // Arrange
        _httpMessageHandler.SetupResponse((_, _) => Task.FromResult(JsonNullResponse()));

        // Act
        HashSet<(long SeriesId, long SeasonNumber, long EpisodeId)> episodes = await _client.GetRecentlyGrabbedEpisodesAsync(_arrInstance, DateTimeOffset.UtcNow);

        // Assert
        episodes.ShouldBeEmpty();
    }

    [Fact]
    public async Task GetRecentlyGrabbedEpisodesAsync_TheArrRefused_Throws()
    {
        // Arrange
        _httpMessageHandler.SetupResponse(HttpStatusCode.InternalServerError);

        // Act, Assert
        await Should.ThrowAsync<HttpRequestException>(
            () => _client.GetRecentlyGrabbedEpisodesAsync(_arrInstance, DateTimeOffset.UtcNow));
    }

    #endregion

    #region GetMissingEpisodesAsync / GetCutoffUnmetEpisodesAsync

    [Fact]
    public async Task GetMissingEpisodesAsync_BuildsExpectedUri()
    {
        // Arrange
        _httpMessageHandler.SetupResponse((_, _) => Task.FromResult(JsonResponse(new ArrPagedResponse<SearchableEpisode>())));

        // Act
        await _client.GetMissingEpisodesAsync(_arrInstance, monitored: true);

        // Assert
        HttpRequestMessage request = _httpMessageHandler.CapturedRequests.ShouldHaveSingleItem();
        request.RequestUri!.AbsolutePath.ShouldBe("/api/v3/wanted/missing");
        request.RequestUri.Query.ShouldBe("?page=1&pageSize=1000&monitored=true");
    }

    [Fact]
    public async Task GetCutoffUnmetEpisodesAsync_MonitoredFalse_BuildsExpectedUri()
    {
        // Arrange
        _httpMessageHandler.SetupResponse((_, _) => Task.FromResult(JsonResponse(new ArrPagedResponse<SearchableEpisode>())));

        // Act
        await _client.GetCutoffUnmetEpisodesAsync(_arrInstance, monitored: false);

        // Assert
        HttpRequestMessage request = _httpMessageHandler.CapturedRequests.ShouldHaveSingleItem();
        request.RequestUri!.AbsolutePath.ShouldBe("/api/v3/wanted/cutoff");
        request.RequestUri.Query.ShouldBe("?page=1&pageSize=1000&monitored=false");
    }

    [Fact]
    public async Task GetMissingEpisodesAsync_AccumulatesPagesAndParsesSeriesId()
    {
        // Arrange
        _httpMessageHandler.SetupResponse((_, _) =>
        {
            int page = _httpMessageHandler.CapturedRequests.Count;
            ArrPagedResponse<SearchableEpisode> response = page == 1
                ? new ArrPagedResponse<SearchableEpisode>
                {
                    TotalRecords = 2,
                    Records = [new SearchableEpisode { Id = 1, SeriesId = 10, SeasonNumber = 1, EpisodeNumber = 1 }],
                }
                : new ArrPagedResponse<SearchableEpisode>
                {
                    TotalRecords = 2,
                    Records = [new SearchableEpisode { Id = 2, SeriesId = 11, SeasonNumber = 1, EpisodeNumber = 2 }],
                };
            return Task.FromResult(JsonResponse(response));
        });

        // Act
        List<SearchableEpisode> episodes = await _client.GetMissingEpisodesAsync(_arrInstance, monitored: true);

        // Assert
        episodes.Count.ShouldBe(2);
        episodes[0].SeriesId.ShouldBe(10L);
        episodes[1].SeriesId.ShouldBe(11L);
        _httpMessageHandler.CapturedRequests.Count.ShouldBe(2);
        _httpMessageHandler.CapturedRequests[1].RequestUri!.Query.ShouldBe("?page=2&pageSize=1000&monitored=true");
    }

    [Fact]
    public async Task GetMissingEpisodesAsync_TheArrRefused_Throws()
    {
        // Arrange
        _httpMessageHandler.SetupResponse(HttpStatusCode.NotFound);

        // Act, Assert
        HttpRequestException exception = await Should.ThrowAsync<HttpRequestException>(
            () => _client.GetMissingEpisodesAsync(_arrInstance, monitored: true));
        exception.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    #endregion

    private static HttpResponseMessage JsonResponse<T>(T body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage JsonNullResponse() => new(HttpStatusCode.OK)
    {
        Content = new StringContent("null", Encoding.UTF8, "application/json"),
    };

    /// <summary>
    /// A valid, empty-object <see cref="JsonElement"/>. <see cref="SonarrManualImportCandidate.Quality"/>
    /// and <see cref="SonarrManualImportCandidate.Languages"/> are non-nullable JsonElement properties;
    /// leaving them unset in an object initializer defaults to <c>default(JsonElement)</c>
    /// (ValueKind.Undefined), which JsonSerializer.Serialize throws on.
    /// </summary>
    private static JsonElement EmptyJsonObject() => JsonDocument.Parse("{}").RootElement;

    #endregion

    #region TryManualImportAsync

    [Fact]
    public async Task TryManualImportAsync_SingleCandidate_IssuesManualImportCommand()
    {
        // Arrange
        var record = BuildRecord(1);
        var candidate = new SonarrManualImportCandidate
        {
            Path = "/downloads/show/episode.mkv",
            FolderName = "show",
            Series = new SonarrManualImportCandidateSeries { Id = 1781 },
            Episodes = [new SonarrManualImportEpisode { Id = 91707, HasFile = false }],
            Quality = EmptyJsonObject(),
            Languages = EmptyJsonObject(),
            ReleaseType = "singleEpisode",
            DownloadId = record.DownloadId,
        };

        _httpMessageHandler.SetupResponse((req, _) =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.EndsWith("/manualimport"))
            {
                return Task.FromResult(JsonResponse(new[] { candidate }));
            }

            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath.EndsWith("/command"))
            {
                return Task.FromResult(JsonResponse(new { id = 1L }));
            }

            return Task.FromResult(JsonNullResponse());
        });

        // Act
        bool result = await TryManualImportAsyncPublic(_client, _arrInstance, record);

        // Assert
        result.ShouldBeTrue();
        _httpMessageHandler.CapturedRequests.ShouldContain(
            r => r.Method == HttpMethod.Get && r.RequestUri!.AbsolutePath.EndsWith("/manualimport"));
        var candidateListRequest = _httpMessageHandler.CapturedRequests.First(
            r => r.Method == HttpMethod.Get && r.RequestUri!.AbsolutePath.EndsWith("/manualimport"));
        candidateListRequest.RequestUri!.Query.ShouldBe($"?downloadId={record.DownloadId}");

        _httpMessageHandler.CapturedRequests.ShouldContain(
            r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/command"));
        var commandRequest = _httpMessageHandler.CapturedRequests.First(
            r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/command"));
        commandRequest.RequestUri!.AbsolutePath.ShouldBe("/api/v3/command");
    }

    [Fact]
    public async Task TryManualImportAsync_MultipleCandidates_SkipsWithoutIssuingCommand()
    {
        // Arrange
        var record = BuildRecord(2);
        var candidates = new[]
        {
            new SonarrManualImportCandidate { Path = "/a.mkv", Series = new SonarrManualImportCandidateSeries { Id = 1 }, DownloadId = record.DownloadId, Quality = EmptyJsonObject(), Languages = EmptyJsonObject() },
            new SonarrManualImportCandidate { Path = "/b.mkv", Series = new SonarrManualImportCandidateSeries { Id = 1 }, DownloadId = record.DownloadId, Quality = EmptyJsonObject(), Languages = EmptyJsonObject() },
        };

        _httpMessageHandler.SetupResponse((_, _) => Task.FromResult(JsonResponse(candidates)));

        // Act
        bool result = await TryManualImportAsyncPublic(_client, _arrInstance, record);

        // Assert
        result.ShouldBeFalse();
        _httpMessageHandler.CapturedRequests.ShouldNotContain(r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task TryManualImportAsync_NoCandidates_SkipsWithoutIssuingCommand()
    {
        // Arrange
        var record = BuildRecord(3);
        _httpMessageHandler.SetupResponse((_, _) =>
            Task.FromResult(JsonResponse(Array.Empty<SonarrManualImportCandidate>())));

        // Act
        bool result = await TryManualImportAsyncPublic(_client, _arrInstance, record);

        // Assert
        result.ShouldBeFalse();
        _httpMessageHandler.CapturedRequests.ShouldNotContain(r => r.Method == HttpMethod.Post);
    }

    private void RouteManualImportCandidateAndEpisodeFiles(int candidateCustomFormatScore, long episodeFileId, bool qualityCutoffNotMet, int existingCustomFormatScore)
    {
        var candidate = new SonarrManualImportCandidate
        {
            Path = "/downloads/show/episode.mkv",
            FolderName = "show",
            Series = new SonarrManualImportCandidateSeries { Id = 1781 },
            Episodes = [new SonarrManualImportEpisode { Id = 91707, HasFile = true }],
            Quality = EmptyJsonObject(),
            Languages = EmptyJsonObject(),
            ReleaseType = "singleEpisode",
            DownloadId = "4",
            CustomFormatScore = candidateCustomFormatScore,
        };

        _httpMessageHandler.SetupResponse((req, _) =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.EndsWith("/manualimport"))
            {
                return Task.FromResult(JsonResponse(new[] { candidate }));
            }

            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.EndsWith("/episodefile"))
            {
                return Task.FromResult(JsonResponse(new[]
                {
                    new ArrEpisodeFile
                    {
                        Id = episodeFileId,
                        QualityCutoffNotMet = qualityCutoffNotMet,
                        CustomFormatScore = existingCustomFormatScore,
                    },
                }));
            }

            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath.EndsWith("/command"))
            {
                return Task.FromResult(JsonResponse(new { id = 1L }));
            }

            return Task.FromResult(JsonNullResponse());
        });
    }

    [Fact]
    public async Task TryManualImportAsync_EpisodeHasFileAndCutoffMet_SkipsWithoutIssuingCommand()
    {
        // Arrange — cutoff already met, so not eligible for upgrade regardless of score.
        var record = BuildRecord(4);
        RouteManualImportCandidateAndEpisodeFiles(candidateCustomFormatScore: 100, episodeFileId: 55, qualityCutoffNotMet: false, existingCustomFormatScore: 10);

        // Act
        bool result = await TryManualImportAsyncPublic(_client, _arrInstance, record, episodeHasFile: true, episodeFileId: 55);

        // Assert
        result.ShouldBeFalse();
        _httpMessageHandler.CapturedRequests.ShouldNotContain(r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task TryManualImportAsync_EpisodeHasFileCutoffNotMetButNotHigherScore_SkipsWithoutIssuingCommand()
    {
        // Arrange — cutoff not met, but candidate's score does not exceed the existing file's.
        var record = BuildRecord(4);
        RouteManualImportCandidateAndEpisodeFiles(candidateCustomFormatScore: 10, episodeFileId: 55, qualityCutoffNotMet: true, existingCustomFormatScore: 10);

        // Act
        bool result = await TryManualImportAsyncPublic(_client, _arrInstance, record, episodeHasFile: true, episodeFileId: 55);

        // Assert
        result.ShouldBeFalse();
        _httpMessageHandler.CapturedRequests.ShouldNotContain(r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task TryManualImportAsync_EpisodeHasFileCutoffNotMetAndHigherScore_IssuesManualImportCommand()
    {
        // Arrange — genuine upgrade: cutoff not met AND candidate's score is strictly higher.
        var record = BuildRecord(4);
        RouteManualImportCandidateAndEpisodeFiles(candidateCustomFormatScore: 50, episodeFileId: 55, qualityCutoffNotMet: true, existingCustomFormatScore: 10);

        // Act
        bool result = await TryManualImportAsyncPublic(_client, _arrInstance, record, episodeHasFile: true, episodeFileId: 55);

        // Assert
        result.ShouldBeTrue();
        _httpMessageHandler.CapturedRequests.ShouldContain(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/command"));
    }

    [Fact]
    public async Task TryManualImportAsync_EpisodeHasFileButEpisodeFileIdNull_SkipsWithoutIssuingCommand()
    {
        // Arrange — episode lookup couldn't resolve a file id, so upgrade eligibility is unknown.
        var record = BuildRecord(4);
        RouteManualImportCandidateAndEpisodeFiles(candidateCustomFormatScore: 50, episodeFileId: 55, qualityCutoffNotMet: true, existingCustomFormatScore: 10);

        // Act
        bool result = await TryManualImportAsyncPublic(_client, _arrInstance, record, episodeHasFile: true, episodeFileId: null);

        // Assert
        result.ShouldBeFalse();
        _httpMessageHandler.CapturedRequests.ShouldNotContain(r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task TryManualImportAsync_EpisodeHasFileButNoMatchingEpisodeFile_SkipsWithoutIssuingCommand()
    {
        // Arrange — GetEpisodeFilesAsync returns files, but none match the episode's file id.
        var record = BuildRecord(4);
        RouteManualImportCandidateAndEpisodeFiles(candidateCustomFormatScore: 50, episodeFileId: 55, qualityCutoffNotMet: true, existingCustomFormatScore: 10);

        // Act — a file id that doesn't match the one seeded in the /episodefile response.
        bool result = await TryManualImportAsyncPublic(_client, _arrInstance, record, episodeHasFile: true, episodeFileId: 999);

        // Assert
        result.ShouldBeFalse();
        _httpMessageHandler.CapturedRequests.ShouldNotContain(r => r.Method == HttpMethod.Post);
    }

    #endregion

    #region TryAiAssistedImportAsync

    private static void SetQueueCleanerConfig(QueueCleanerConfig config) => ContextProvider.Set(config);

    private const string TargetMessagePrefix = "Found matching series via grab history";

    private static QueueRecord BuildAiCandidateRecord(
        long id = 1,
        bool episodeHasFile = false,
        string trackedDownloadState = "importBlocked",
        string? message = TargetMessagePrefix + ", but release was matched to series by ID")
    {
        return new QueueRecord
        {
            Id = id,
            // "Show" deliberately overlaps with the default series title ("Show Title") used by
            // SetupSeriesResponse/RouteManualImportAndSeries, so the token-overlap pre-filter
            // (SonarrClient.HasTokenOverlap) does not block these AI-candidate fixtures.
            Title = $"Show.item-{id}",
            DownloadId = id.ToString(),
            Protocol = "usenet",
            SeriesId = 1781,
            EpisodeHasFile = episodeHasFile,
            TrackedDownloadStatus = "warning",
            TrackedDownloadState = trackedDownloadState,
            StatusMessages = message is null
                ? new List<TrackedDownloadStatusMessage> { new() { Title = $"item-{id}", Messages = ["some other message"] } }
                : new List<TrackedDownloadStatusMessage> { new() { Title = $"item-{id}", Messages = [message] } },
        };
    }

    private static QueueCleanerConfig BuildAiImportEnabledConfig(int confidenceThreshold = 75, bool ignorePrivate = false, int skipBudget = 3) => new()
    {
        FailedImport = new FailedImportConfig { IgnorePrivate = ignorePrivate, MaxStrikes = 3, PatternMode = PatternMode.Exclude },
        AiImport = new AiImportConfig
        {
            Enabled = true,
            ConfidenceThreshold = confidenceThreshold,
            TargetMessagePrefix = TargetMessagePrefix,
            SkipBudget = skipBudget,
        },
    };

    private void SetupSeriesResponse(string title = "Show Title", params string[] aliases)
    {
        _httpMessageHandler.SetupResponse((req, _) =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.Contains("/series/"))
            {
                return Task.FromResult(JsonResponse(new
                {
                    id = 1781,
                    title,
                    alternateTitles = aliases.Select(a => new { title = a }).ToArray(),
                }));
            }

            return Task.FromResult(JsonNullResponse());
        });
    }

    private void SetupOllamaSuccess(bool match, int confidence, string reasoning = "reasoning") =>
        _ollamaClient
            .ClassifyAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<DateOnly?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns(new OllamaClassificationResponse(OllamaClassificationOutcome.Success, new OllamaClassificationResult(match, confidence, reasoning)));

    // AC-7: WhisparrV2Client leak guard.
    [Fact]
    public async Task TryAiAssistedImportAsync_WhisparrV2Instance_ReturnsSkippedWithZeroOllamaCalls()
    {
        // Arrange
        var whisparrClient = new WhisparrV2Client(
            Substitute.For<ILogger<WhisparrV2Client>>(),
            Substitute.For<IHttpClientFactory>(),
            _striker,
            _dryRunInterceptor,
            _ollamaClient,
            _aiImportBudget,
            _cache);
        SetQueueCleanerConfig(BuildAiImportEnabledConfig());
        var instance = new ArrInstance
        {
            Name = "whisparr",
            ArrConfig = new ArrConfig { Type = InstanceType.Whisparr },
            Version = 2,
            Url = new Uri("http://localhost:6969/"),
            ApiKey = "key",
        };
        var record = BuildAiCandidateRecord();

        // Act
        var outcome = await whisparrClient.TryAiAssistedImportAsync(instance, record, isPrivateDownload: false);

        // Assert
        outcome.ShouldBe(AiImportOutcome.Skipped);
        await _ollamaClient.DidNotReceive().ClassifyAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<DateOnly?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>());
    }

    // AC-7b: SportarrClient leak guard.
    [Fact]
    public async Task TryAiAssistedImportAsync_SportarrInstance_ReturnsSkippedWithZeroOllamaCalls()
    {
        // Arrange
        var sportarrClient = new SportarrClient(
            Substitute.For<ILogger<SportarrClient>>(),
            Substitute.For<IHttpClientFactory>(),
            _striker,
            _dryRunInterceptor);
        SetQueueCleanerConfig(BuildAiImportEnabledConfig());
        var instance = new ArrInstance
        {
            Name = "sportarr",
            ArrConfig = new ArrConfig { Type = InstanceType.Sportarr },
            Url = new Uri("http://localhost:6970/"),
            ApiKey = "key",
        };
        var record = BuildAiCandidateRecord();

        // Act
        var outcome = await sportarrClient.TryAiAssistedImportAsync(instance, record, isPrivateDownload: false);

        // Assert
        outcome.ShouldBe(AiImportOutcome.Skipped);
        await _ollamaClient.DidNotReceive().ClassifyAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<DateOnly?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>());
    }

    // AC-8: non-Sonarr real instance types.
    [Theory]
    [InlineData(InstanceType.Radarr)]
    [InlineData(InstanceType.Lidarr)]
    [InlineData(InstanceType.Readarr)]
    [InlineData(InstanceType.Whisparr)]
    [InlineData(InstanceType.Sportarr)]
    [InlineData(InstanceType.LazyLibrarian)]
    public async Task TryAiAssistedImportAsync_NonSonarrInstanceType_ReturnsSkippedWithZeroOllamaCalls(InstanceType instanceType)
    {
        // Arrange
        SetQueueCleanerConfig(BuildAiImportEnabledConfig());
        var instance = new ArrInstance
        {
            Name = "instance",
            ArrConfig = new ArrConfig { Type = instanceType },
            Url = new Uri("http://localhost:8989/"),
            ApiKey = "key",
        };
        var record = BuildAiCandidateRecord();

        // Act
        var outcome = await _client.TryAiAssistedImportAsync(instance, record, isPrivateDownload: false);

        // Assert
        outcome.ShouldBe(AiImportOutcome.Skipped);
        await _ollamaClient.DidNotReceive().ClassifyAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<DateOnly?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>());
    }

    // AC-13: private tracker + IgnorePrivate.
    [Fact]
    public async Task TryAiAssistedImportAsync_IgnorePrivateAndIsPrivate_ReturnsSkippedWithZeroOllamaCalls()
    {
        // Arrange
        SetQueueCleanerConfig(BuildAiImportEnabledConfig(ignorePrivate: true));
        var record = BuildAiCandidateRecord();

        // Act
        var outcome = await _client.TryAiAssistedImportAsync(_arrInstance, record, isPrivateDownload: true);

        // Assert
        outcome.ShouldBe(AiImportOutcome.Skipped);
        await _ollamaClient.DidNotReceive().ClassifyAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<DateOnly?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>());
    }

    // Feature disabled.
    [Fact]
    public async Task TryAiAssistedImportAsync_FeatureDisabled_ReturnsSkippedWithZeroOllamaCalls()
    {
        // Arrange
        var config = BuildAiImportEnabledConfig();
        config.AiImport = config.AiImport with { Enabled = false };
        SetQueueCleanerConfig(config);
        var record = BuildAiCandidateRecord();

        // Act
        var outcome = await _client.TryAiAssistedImportAsync(_arrInstance, record, isPrivateDownload: false);

        // Assert
        outcome.ShouldBe(AiImportOutcome.Skipped);
        await _ollamaClient.DidNotReceive().ClassifyAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<DateOnly?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>());
    }

    // AC-6 / AC-48-adjacent: non-candidate message does not invoke the AI path.
    [Fact]
    public async Task TryAiAssistedImportAsync_NonCandidateMessage_ReturnsSkippedWithZeroOllamaCalls()
    {
        // Arrange
        SetQueueCleanerConfig(BuildAiImportEnabledConfig());
        var record = BuildAiCandidateRecord(message: "No files found are eligible for import in ...");

        // Act
        var outcome = await _client.TryAiAssistedImportAsync(_arrInstance, record, isPrivateDownload: false);

        // Assert
        outcome.ShouldBe(AiImportOutcome.Skipped);
        await _ollamaClient.DidNotReceive().ClassifyAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<DateOnly?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>());
    }

    // AC-49: message must live in .Messages[], not .Title.
    [Fact]
    public async Task TryAiAssistedImportAsync_TargetPrefixOnlyInTitle_ReturnsSkippedWithZeroOllamaCalls()
    {
        // Arrange
        SetQueueCleanerConfig(BuildAiImportEnabledConfig());
        var record = BuildAiCandidateRecord() with
        {
            StatusMessages = new List<TrackedDownloadStatusMessage>
            {
                new() { Title = TargetMessagePrefix + " some release name", Messages = ["unrelated"] },
            },
        };

        // Act
        var outcome = await _client.TryAiAssistedImportAsync(_arrInstance, record, isPrivateDownload: false);

        // Assert
        outcome.ShouldBe(AiImportOutcome.Skipped);
        await _ollamaClient.DidNotReceive().ClassifyAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<DateOnly?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>());
    }

    // AC-48: candidacy must not depend on TrackedDownloadState.
    [Theory]
    [InlineData("downloading")]
    [InlineData("importPending")]
    [InlineData("importFailed")]
    [InlineData("someUnknownFutureState")]
    public async Task TryAiAssistedImportAsync_CandidacyIgnoresTrackedDownloadState(string trackedDownloadState)
    {
        // Arrange
        SetQueueCleanerConfig(BuildAiImportEnabledConfig());
        SetupSeriesResponse();
        SetupOllamaSuccess(match: true, confidence: 90);
        var record = BuildAiCandidateRecord(trackedDownloadState: trackedDownloadState);
        RouteManualImportAndSeries();

        // Act
        await _client.TryAiAssistedImportAsync(_arrInstance, record, isPrivateDownload: false);

        // Assert — Ollama was invoked regardless of trackedDownloadState.
        await _ollamaClient.Received(1).ClassifyAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<DateOnly?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>());
    }

    // AC-14: dry run short-circuits before any HTTP call.
    [Fact]
    public async Task TryAiAssistedImportAsync_DryRun_ReturnsSkippedBeforeAnyHttpCall()
    {
        // Arrange
        SetQueueCleanerConfig(BuildAiImportEnabledConfig());
        _dryRunInterceptor.IsDryRunEnabled().Returns(true);
        var record = BuildAiCandidateRecord();

        // Act
        var outcome = await _client.TryAiAssistedImportAsync(_arrInstance, record, isPrivateDownload: false);

        // Assert
        outcome.ShouldBe(AiImportOutcome.Skipped);
        await _ollamaClient.DidNotReceive().ClassifyAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<DateOnly?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>());
        _httpMessageHandler.CapturedRequests.ShouldBeEmpty();
    }

    // AC-15: dry-run log only fires for genuine candidates (behavioural proxy: outcome/Ollama calls
    // differ between a candidate and a non-candidate under dry run).
    [Fact]
    public async Task TryAiAssistedImportAsync_DryRun_NonCandidate_MakesNoHttpCallsEither()
    {
        // Arrange
        SetQueueCleanerConfig(BuildAiImportEnabledConfig());
        _dryRunInterceptor.IsDryRunEnabled().Returns(true);
        var record = BuildAiCandidateRecord(message: "unrelated message");

        // Act
        var outcome = await _client.TryAiAssistedImportAsync(_arrInstance, record, isPrivateDownload: false);

        // Assert — candidacy guard (guard 5) runs before the dry-run guard (guard 6), so a
        // non-candidate never reaches — and never logs — the dry-run branch.
        outcome.ShouldBe(AiImportOutcome.Skipped);
        _httpMessageHandler.CapturedRequests.ShouldBeEmpty();
    }

    // Circuit breaker / tick budget exhausted.
    [Fact]
    public async Task TryAiAssistedImportAsync_BudgetExhausted_ReturnsSkippedWithZeroOllamaCalls()
    {
        // Arrange
        SetQueueCleanerConfig(BuildAiImportEnabledConfig());
        _aiImportBudget.CanCallOllama().Returns(false);
        var record = BuildAiCandidateRecord();

        // Act
        var outcome = await _client.TryAiAssistedImportAsync(_arrInstance, record, isPrivateDownload: false);

        // Assert
        outcome.ShouldBe(AiImportOutcome.Skipped);
        await _ollamaClient.DidNotReceive().ClassifyAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<DateOnly?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>());
    }

    // Low confidence -> FallThrough.
    [Fact]
    public async Task TryAiAssistedImportAsync_LowConfidence_ReturnsFallThroughWithoutImporting()
    {
        // Arrange
        SetQueueCleanerConfig(BuildAiImportEnabledConfig(confidenceThreshold: 75));
        SetupSeriesResponse();
        SetupOllamaSuccess(match: true, confidence: 50);
        var record = BuildAiCandidateRecord();

        // Act
        var outcome = await _client.TryAiAssistedImportAsync(_arrInstance, record, isPrivateDownload: false);

        // Assert
        outcome.ShouldBe(AiImportOutcome.FallThrough);
        _httpMessageHandler.CapturedRequests.ShouldNotContain(r => r.Method == HttpMethod.Post);
    }

    // No match -> FallThrough.
    [Fact]
    public async Task TryAiAssistedImportAsync_NoMatch_ReturnsFallThroughWithoutImporting()
    {
        // Arrange
        SetQueueCleanerConfig(BuildAiImportEnabledConfig());
        SetupSeriesResponse();
        SetupOllamaSuccess(match: false, confidence: 100);
        var record = BuildAiCandidateRecord();

        // Act
        var outcome = await _client.TryAiAssistedImportAsync(_arrInstance, record, isPrivateDownload: false);

        // Assert
        outcome.ShouldBe(AiImportOutcome.FallThrough);
        _httpMessageHandler.CapturedRequests.ShouldNotContain(r => r.Method == HttpMethod.Post);
    }

    // AC-33: confidence exactly at the threshold (75) with match: true yields Imported.
    [Fact]
    public async Task TryAiAssistedImportAsync_ConfidenceExactlyAtThreshold_ReturnsImported()
    {
        // Arrange
        SetQueueCleanerConfig(BuildAiImportEnabledConfig(confidenceThreshold: 75));
        var record = BuildAiCandidateRecord();
        RouteManualImportAndSeries();
        SetupOllamaSuccess(match: true, confidence: 75);

        // Act
        var outcome = await _client.TryAiAssistedImportAsync(_arrInstance, record, isPrivateDownload: false);

        // Assert
        outcome.ShouldBe(AiImportOutcome.Imported);
        _httpMessageHandler.CapturedRequests.ShouldContain(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/command"));
    }

    // AC-33: confidence one point below the threshold (74) with match: true yields FallThrough.
    [Fact]
    public async Task TryAiAssistedImportAsync_ConfidenceOneBelowThreshold_ReturnsFallThrough()
    {
        // Arrange
        SetQueueCleanerConfig(BuildAiImportEnabledConfig(confidenceThreshold: 75));
        SetupSeriesResponse();
        SetupOllamaSuccess(match: true, confidence: 74);
        var record = BuildAiCandidateRecord();

        // Act
        var outcome = await _client.TryAiAssistedImportAsync(_arrInstance, record, isPrivateDownload: false);

        // Assert
        outcome.ShouldBe(AiImportOutcome.FallThrough);
        _httpMessageHandler.CapturedRequests.ShouldNotContain(r => r.Method == HttpMethod.Post);
    }

    // AC-22: idempotency key format is DownloadId + instance.Url, matching CacheKeys.
    // DownloadMarkedForRemoval's existing convention. Asserted behaviourally: a record whose
    // DownloadId differs only by case still hits the same cache entry (ToLowerInvariant), while a
    // different Url does not (covered by AC-22b above).
    [Fact]
    public async Task TryAiAssistedImportAsync_AfterImported_DownloadIdCaseInsensitive_SubsequentTickReturnsSkipped()
    {
        // Arrange
        SetQueueCleanerConfig(BuildAiImportEnabledConfig());
        var record = BuildAiCandidateRecord() with { DownloadId = "abc123def456" };
        RouteManualImportAndSeries();
        SetupOllamaSuccess(match: true, confidence: 90);

        var first = await _client.TryAiAssistedImportAsync(_arrInstance, record, isPrivateDownload: false);
        first.ShouldBe(AiImportOutcome.Imported);
        _ollamaClient.ClearReceivedCalls();

        var upperCaseIdRecord = record with { DownloadId = record.DownloadId.ToUpperInvariant() };

        // Act
        var second = await _client.TryAiAssistedImportAsync(_arrInstance, upperCaseIdRecord, isPrivateDownload: false);

        // Assert
        second.ShouldBe(AiImportOutcome.Skipped);
        await _ollamaClient.DidNotReceive().ClassifyAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<DateOnly?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>());
    }

    // AC-50 / AC-50b: EpisodeHasFile suppresses the import but classification still happens/logs.
    [Fact]
    public async Task TryAiAssistedImportAsync_EpisodeHasFile_ClassifiesButDoesNotImport()
    {
        // Arrange
        SetQueueCleanerConfig(BuildAiImportEnabledConfig());
        SetupSeriesResponse();
        SetupOllamaSuccess(match: true, confidence: 95);
        var record = BuildAiCandidateRecord(episodeHasFile: true);

        // Act
        var outcome = await _client.TryAiAssistedImportAsync(_arrInstance, record, isPrivateDownload: false);

        // Assert — classification WAS performed (Ollama called), but no manual-import command issued.
        outcome.ShouldBe(AiImportOutcome.FallThrough);
        await _ollamaClient.Received(1).ClassifyAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<DateOnly?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>());
        _httpMessageHandler.CapturedRequests.ShouldNotContain(r => r.Method == HttpMethod.Post);
    }

    // High confidence + no existing file -> Imported.
    [Fact]
    public async Task TryAiAssistedImportAsync_HighConfidenceNoExistingFile_IssuesManualImportAndReturnsImported()
    {
        // Arrange
        SetQueueCleanerConfig(BuildAiImportEnabledConfig());
        var record = BuildAiCandidateRecord();
        RouteManualImportAndSeries();
        SetupOllamaSuccess(match: true, confidence: 90);

        // Act
        var outcome = await _client.TryAiAssistedImportAsync(_arrInstance, record, isPrivateDownload: false);

        // Assert
        outcome.ShouldBe(AiImportOutcome.Imported);
        _httpMessageHandler.CapturedRequests.ShouldContain(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/command"));
    }

    // AC-21: idempotency — a subsequent tick for the same DownloadId+Url after Imported returns Skipped.
    [Fact]
    public async Task TryAiAssistedImportAsync_AfterImported_SubsequentTickReturnsSkippedWithoutCallingOllama()
    {
        // Arrange
        SetQueueCleanerConfig(BuildAiImportEnabledConfig());
        var record = BuildAiCandidateRecord();
        RouteManualImportAndSeries();
        SetupOllamaSuccess(match: true, confidence: 90);

        var first = await _client.TryAiAssistedImportAsync(_arrInstance, record, isPrivateDownload: false);
        first.ShouldBe(AiImportOutcome.Imported);
        _ollamaClient.ClearReceivedCalls();
        _httpMessageHandler.CapturedRequests.Clear();

        // Act
        var second = await _client.TryAiAssistedImportAsync(_arrInstance, record, isPrivateDownload: false);

        // Assert
        second.ShouldBe(AiImportOutcome.Skipped);
        await _ollamaClient.DidNotReceive().ClassifyAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<DateOnly?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>());
        _httpMessageHandler.CapturedRequests.ShouldBeEmpty();
    }

    // AC-22b: two distinct Sonarr instances sharing a DownloadId do not collide.
    [Fact]
    public async Task TryAiAssistedImportAsync_TwoInstancesSameDownloadId_DoNotSuppressEachOther()
    {
        // Arrange
        SetQueueCleanerConfig(BuildAiImportEnabledConfig());
        var record = BuildAiCandidateRecord();
        RouteManualImportAndSeries();
        SetupOllamaSuccess(match: true, confidence: 90);

        var instanceA = _arrInstance;
        var instanceB = new ArrInstance
        {
            Name = "sonarr-b",
            ArrConfig = new ArrConfig { Type = InstanceType.Sonarr },
            Url = new Uri("http://localhost:8990/"),
            ApiKey = "api-key-b",
        };

        var resultA = await _client.TryAiAssistedImportAsync(instanceA, record, isPrivateDownload: false);
        resultA.ShouldBe(AiImportOutcome.Imported);

        // Act
        var resultB = await _client.TryAiAssistedImportAsync(instanceB, record, isPrivateDownload: false);

        // Assert — instance B's import is not suppressed by instance A's cache entry.
        resultB.ShouldBe(AiImportOutcome.Imported);
        await _ollamaClient.Received(2).ClassifyAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<DateOnly?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>());
    }

    // AC-23/AC-24: consecutive-skip budget.
    [Fact]
    public async Task TryAiAssistedImportAsync_SkipBudgetExhausted_BypassesAiPathEntirely()
    {
        // Arrange — every classification attempt fails at the transport level, exhausting the
        // per-DownloadId skip budget (default in this test: 3).
        SetQueueCleanerConfig(BuildAiImportEnabledConfig(skipBudget: 3));
        SetupSeriesResponse();
        _ollamaClient
            .ClassifyAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<DateOnly?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns(new OllamaClassificationResponse(OllamaClassificationOutcome.TransportFailure));
        var record = BuildAiCandidateRecord();

        for (int i = 0; i < 3; i++)
        {
            var outcome = await _client.TryAiAssistedImportAsync(_arrInstance, record, isPrivateDownload: false);
            outcome.ShouldBe(AiImportOutcome.Skipped);
        }

        _ollamaClient.ClearReceivedCalls();

        // Act — the 4th consecutive attempt should bypass Ollama entirely (skip budget exhausted).
        var finalOutcome = await _client.TryAiAssistedImportAsync(_arrInstance, record, isPrivateDownload: false);

        // Assert
        finalOutcome.ShouldBe(AiImportOutcome.Skipped);
        await _ollamaClient.DidNotReceive().ClassifyAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<DateOnly?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>());
    }

    // AC-24: the consecutive-skip counter resets on a FallThrough/Imported outcome.
    [Fact]
    public async Task TryAiAssistedImportAsync_ConsecutiveSkipCounter_ResetsOnFallThrough()
    {
        // Arrange
        SetQueueCleanerConfig(BuildAiImportEnabledConfig(skipBudget: 3));
        SetupSeriesResponse();
        var record = BuildAiCandidateRecord();

        // Two transport failures (2 of 3 skip budget consumed)...
        _ollamaClient
            .ClassifyAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<DateOnly?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns(new OllamaClassificationResponse(OllamaClassificationOutcome.TransportFailure));
        await _client.TryAiAssistedImportAsync(_arrInstance, record, isPrivateDownload: false);
        await _client.TryAiAssistedImportAsync(_arrInstance, record, isPrivateDownload: false);

        // ...then a successful low-confidence classification (FallThrough) resets the counter.
        SetupOllamaSuccess(match: true, confidence: 10);
        var fallThroughOutcome = await _client.TryAiAssistedImportAsync(_arrInstance, record, isPrivateDownload: false);
        fallThroughOutcome.ShouldBe(AiImportOutcome.FallThrough);

        // Two more transport failures should not exhaust the budget, since the counter reset.
        _ollamaClient
            .ClassifyAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<DateOnly?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns(new OllamaClassificationResponse(OllamaClassificationOutcome.TransportFailure));
        await _client.TryAiAssistedImportAsync(_arrInstance, record, isPrivateDownload: false);
        await _client.TryAiAssistedImportAsync(_arrInstance, record, isPrivateDownload: false);
        _ollamaClient.ClearReceivedCalls();

        // Act — the 3rd failure since the reset should still call Ollama (budget not yet exhausted).
        _ollamaClient
            .ClassifyAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<DateOnly?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns(new OllamaClassificationResponse(OllamaClassificationOutcome.TransportFailure));
        await _client.TryAiAssistedImportAsync(_arrInstance, record, isPrivateDownload: false);

        // Assert
        await _ollamaClient.Received(1).ClassifyAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<DateOnly?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>());
    }

    // AC-25: skip-budget exhaustion is logged once at Warning level, naming the record and
    // reason, and does not recur every subsequent tick (i.e. once the budget is already
    // exhausted, later attempts that bypass Ollama entirely must not log the warning again).
    [Fact]
    public async Task TryAiAssistedImportAsync_SkipBudgetExhausted_LogsWarningOnceNotOnSubsequentTicks()
    {
        // Arrange
        SetQueueCleanerConfig(BuildAiImportEnabledConfig(skipBudget: 3));
        SetupSeriesResponse();
        _ollamaClient
            .ClassifyAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<DateOnly?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns(new OllamaClassificationResponse(OllamaClassificationOutcome.TransportFailure));
        var record = BuildAiCandidateRecord();

        for (int i = 0; i < 3; i++)
        {
            await _client.TryAiAssistedImportAsync(_arrInstance, record, isPrivateDownload: false);
        }

        // Act — two further ticks after the budget is already exhausted.
        await _client.TryAiAssistedImportAsync(_arrInstance, record, isPrivateDownload: false);
        await _client.TryAiAssistedImportAsync(_arrInstance, record, isPrivateDownload: false);

        // Assert — the "skip budget exhausted" warning fires exactly once (on the 4th attempt,
        // the first to observe the budget as exhausted), not again on the 5th.
        _logger.HasLogContaining(LogLevel.Warning, "skip budget exhausted", count: 1).ShouldBeTrue();
    }

    // Regression test: the skip counter and its "budget exhausted" warning flag must use an
    // ABSOLUTE expiration, not a sliding one. Once the budget is exhausted, every subsequent tick
    // reads both entries (to re-check whether the budget is still exhausted) before the
    // exhaustion branch returns - with a sliding expiration, that very read would renew the
    // window on every tick and the entries would never actually expire, permanently stalling the
    // download regardless of how long the app keeps running. Asserted directly against the
    // shared options object (rather than via a time-advancing cache test, which this test project
    // has no deterministic clock/TimeProvider infrastructure for) since it is the exact property
    // that must never regress back to sliding.
    [Fact]
    public void AiImportSkipCacheEntryOptions_UsesAbsoluteNotSlidingExpiration()
    {
        var field = typeof(SonarrClient).GetField(
            "AiImportSkipCacheEntryOptions",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var options = (MemoryCacheEntryOptions)field.GetValue(null)!;

        options.AbsoluteExpirationRelativeToNow.ShouldNotBeNull();
        options.SlidingExpiration.ShouldBeNull();
    }

    private void RouteManualImportAndSeries()
    {
        var candidate = new SonarrManualImportCandidate
        {
            Path = "/downloads/show/episode.mkv",
            FolderName = "show",
            Series = new SonarrManualImportCandidateSeries { Id = 1781 },
            Episodes = [new SonarrManualImportEpisode { Id = 91707, HasFile = false }],
            Quality = EmptyJsonObject(),
            Languages = EmptyJsonObject(),
            ReleaseType = "singleEpisode",
            DownloadId = "1",
        };

        _httpMessageHandler.SetupResponse((req, _) =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.Contains("/series/"))
            {
                return Task.FromResult(JsonResponse(new { id = 1781, title = "Show Title", alternateTitles = Array.Empty<object>() }));
            }

            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.EndsWith("/manualimport"))
            {
                return Task.FromResult(JsonResponse(new[] { candidate }));
            }

            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath.EndsWith("/command"))
            {
                return Task.FromResult(JsonResponse(new { id = 1L }));
            }

            return Task.FromResult(JsonNullResponse());
        });
    }

    #endregion

    #region TryAiAssistedImportAsync - token-overlap pre-filter

    // The pre-filter blocks a release with zero real textual relationship to the assigned series
    // before Ollama is ever called.
    [Fact]
    public async Task TryAiAssistedImportAsync_ReleaseTitleUnrelatedToSeriesTitle_ReturnsSkippedWithZeroOllamaCalls()
    {
        // Arrange
        SetQueueCleanerConfig(BuildAiImportEnabledConfig());
        SetupSeriesResponse(title: "Completely Unrelated Series Name");
        var record = BuildAiCandidateRecord() with { Title = "Some.Random.Show.S01E01.1080p.WEB-DL" };

        // Act
        var outcome = await _client.TryAiAssistedImportAsync(_arrInstance, record, isPrivateDownload: false);

        // Assert
        outcome.ShouldBe(AiImportOutcome.Skipped);
        await _ollamaClient.DidNotReceive().ClassifyAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<DateOnly?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>());
    }

    // A release sharing at least one significant token with the series TITLE passes the filter
    // and reaches Ollama.
    [Fact]
    public async Task TryAiAssistedImportAsync_ReleaseTitleSharesTokenWithSeriesTitle_ReachesOllama()
    {
        // Arrange
        SetQueueCleanerConfig(BuildAiImportEnabledConfig());
        SetupSeriesResponse(title: "The Ghost In The Shell");
        SetupOllamaSuccess(match: true, confidence: 90);
        var record = BuildAiCandidateRecord() with { Title = "Ghost.In.The.Shell.S01E06.1080p.WEB-DL" };

        // Act
        await _client.TryAiAssistedImportAsync(_arrInstance, record, isPrivateDownload: false);

        // Assert
        await _ollamaClient.Received(1).ClassifyAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<DateOnly?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>());
    }

    // A release with no overlap with the series title, but overlapping an ALIAS, still passes.
    [Fact]
    public async Task TryAiAssistedImportAsync_ReleaseTitleSharesTokenWithAliasOnly_ReachesOllama()
    {
        // Arrange
        SetQueueCleanerConfig(BuildAiImportEnabledConfig());
        SetupSeriesResponse(title: "The Ghost In The Shell", aliases: "Koukaku Kidoutai");
        SetupOllamaSuccess(match: true, confidence: 90);
        // "Kidoutai" is an exact token shared with the alias, even though it shares nothing with
        // the series title itself.
        var record = BuildAiCandidateRecord() with { Title = "Kidoutai.S01E06.1080p.WEB-DL" };

        // Act
        await _client.TryAiAssistedImportAsync(_arrInstance, record, isPrivateDownload: false);

        // Assert
        await _ollamaClient.Received(1).ClassifyAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<DateOnly?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>());
    }

    // KNOWN LIMITATION: matching is exact-token only after normalisation. It does NOT account for
    // transliteration/spelling variants of the same underlying word. The real production release
    // "Kokaku.Kidotai...276E06..." against the real alias "Koukaku Kidoutai (2026)" does NOT
    // overlap under this implementation ("kokaku" != "koukaku", "kidotai" != "kidoutai") - this
    // test documents that gap rather than claiming it is handled. In production this specific
    // case is expected to pass the pre-filter only via a token that DOES match exactly (e.g. a
    // shared season/episode marker is excluded by the length>2 rule, so in the worst case a
    // release like this can still be blocked by the pre-filter even though it is the correct
    // match) - the primary fix for this exact scenario is the year/air-date enrichment sent to
    // Ollama, not this pre-filter.
    [Fact]
    public async Task TryAiAssistedImportAsync_TransliterationVariant_DoesNotOverlap_KnownLimitation()
    {
        // Arrange
        SetQueueCleanerConfig(BuildAiImportEnabledConfig());
        SetupSeriesResponse(title: "The Ghost In The Shell", aliases: "Koukaku Kidoutai (2026)");
        var record = BuildAiCandidateRecord() with { Title = "Kokaku.Kidotai.S01E06.1080p.AMZN.WEB-DL" };

        // Act
        var outcome = await _client.TryAiAssistedImportAsync(_arrInstance, record, isPrivateDownload: false);

        // Assert - documents the known gap: this real match is filtered out by exact-token
        // matching alone.
        outcome.ShouldBe(AiImportOutcome.Skipped);
        await _ollamaClient.DidNotReceive().ClassifyAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<DateOnly?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>());
    }

    #endregion

    #region TryAiAssistedImportAsync - Ollama request enrichment (year / episode title / air date)

    /// <summary>
    /// Routes series lookup, manual-import candidates, the import command, and the episode
    /// lookup all from a single handler (FakeHttpMessageHandler.SetupResponse replaces the
    /// handler wholesale, so these must be combined rather than layered on top of
    /// RouteManualImportAndSeries).
    /// </summary>
    private void RouteManualImportSeriesAndEpisode(
        long episodeId,
        string? episodeTitle,
        DateOnly? episodeAirDate,
        int runtime = 0,
        int? seasonNumber = null,
        int? episodeNumber = null,
        int? absoluteEpisodeNumber = null)
    {
        var candidate = new SonarrManualImportCandidate
        {
            Path = "/downloads/show/episode.mkv",
            FolderName = "show",
            Series = new SonarrManualImportCandidateSeries { Id = 1781 },
            Episodes = [new SonarrManualImportEpisode { Id = 91707, HasFile = false }],
            Quality = EmptyJsonObject(),
            Languages = EmptyJsonObject(),
            ReleaseType = "singleEpisode",
            DownloadId = "1",
        };

        _httpMessageHandler.SetupResponse((req, _) =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.EndsWith("/episode"))
            {
                if (episodeTitle is null)
                {
                    return Task.FromResult(JsonNullResponse());
                }

                return Task.FromResult(JsonResponse(new[]
                {
                    new
                    {
                        id = episodeId,
                        title = episodeTitle,
                        airDate = episodeAirDate!.Value.ToString("yyyy-MM-dd"),
                        seasonNumber = seasonNumber ?? 0,
                        episodeNumber = episodeNumber ?? 0,
                        absoluteEpisodeNumber,
                    },
                }));
            }

            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.Contains("/series/"))
            {
                return Task.FromResult(JsonResponse(new { id = 1781, title = "Show Title", alternateTitles = Array.Empty<object>(), runtime }));
            }

            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.EndsWith("/manualimport"))
            {
                return Task.FromResult(JsonResponse(new[] { candidate }));
            }

            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath.EndsWith("/command"))
            {
                return Task.FromResult(JsonResponse(new { id = 1L }));
            }

            return Task.FromResult(JsonNullResponse());
        });
    }

    // The series' Year and the fetched episode's Title/AirDate are threaded through to
    // IOllamaClient.ClassifyAsync.
    [Fact]
    public async Task TryAiAssistedImportAsync_SeriesYearAndEpisodeFound_PassesEnrichedFieldsToClassifyAsync()
    {
        // Arrange
        SetQueueCleanerConfig(BuildAiImportEnabledConfig());
        var record = BuildAiCandidateRecord() with { EpisodeId = 91707 };
        RouteManualImportSeriesAndEpisode(91707, "EPISODE 06: DUMB BARTER", new DateOnly(2026, 8, 11));
        SetupOllamaSuccess(match: true, confidence: 90);

        // Act
        await _client.TryAiAssistedImportAsync(_arrInstance, record, isPrivateDownload: false);

        // Assert
        await _ollamaClient.Received(1).ClassifyAsync(
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<IReadOnlyList<string>>(),
            Arg.Any<int?>(),
            "EPISODE 06: DUMB BARTER",
            new DateOnly(2026, 8, 11),
            Arg.Any<int?>(),
            Arg.Any<int?>(),
            Arg.Any<int?>(),
            Arg.Any<int?>(),
            Arg.Any<CancellationToken>());
    }

    // When the episode lookup fails/returns nothing, classification still proceeds using
    // series-level data only (episode title/air date passed as null) rather than being blocked.
    [Fact]
    public async Task TryAiAssistedImportAsync_EpisodeLookupFails_FallsBackToSeriesLevelClassificationOnly()
    {
        // Arrange
        SetQueueCleanerConfig(BuildAiImportEnabledConfig());
        var record = BuildAiCandidateRecord() with { EpisodeId = 91707 };
        RouteManualImportSeriesAndEpisode(91707, episodeTitle: null, episodeAirDate: null); // episode lookup returns null -> falls back
        SetupOllamaSuccess(match: true, confidence: 90);

        // Act
        var outcome = await _client.TryAiAssistedImportAsync(_arrInstance, record, isPrivateDownload: false);

        // Assert - classification still happens (not treated as a hard blocker).
        outcome.ShouldBe(AiImportOutcome.Imported);
        await _ollamaClient.Received(1).ClassifyAsync(
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<IReadOnlyList<string>>(),
            Arg.Any<int?>(),
            Arg.Is<string?>((string?)null),
            Arg.Is<DateOnly?>((DateOnly?)null),
            Arg.Any<int?>(),
            Arg.Any<int?>(),
            Arg.Any<int?>(),
            Arg.Any<int?>(),
            Arg.Any<CancellationToken>());
    }

    // The series' Runtime is threaded through to IOllamaClient.ClassifyAsync, mirroring the same
    // 0 -> null treatment already applied to Year (see SonarrClient.cs's ClassifyAsync call site).
    [Fact]
    public async Task TryAiAssistedImportAsync_SeriesRuntimeNonZero_PassesRuntimeMinutesToClassifyAsync()
    {
        // Arrange
        SetQueueCleanerConfig(BuildAiImportEnabledConfig());
        var record = BuildAiCandidateRecord() with { EpisodeId = 91707 };
        RouteManualImportSeriesAndEpisode(91707, episodeTitle: null, episodeAirDate: null, runtime: 42);
        SetupOllamaSuccess(match: true, confidence: 90);

        // Act
        await _client.TryAiAssistedImportAsync(_arrInstance, record, isPrivateDownload: false);

        // Assert
        await _ollamaClient.Received(1).ClassifyAsync(
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<IReadOnlyList<string>>(),
            Arg.Any<int?>(),
            Arg.Is<string?>((string?)null),
            Arg.Is<DateOnly?>((DateOnly?)null),
            Arg.Is<int?>(42),
            Arg.Any<int?>(),
            Arg.Any<int?>(),
            Arg.Any<int?>(),
            Arg.Any<CancellationToken>());
    }

    // A series Runtime of 0 (Sonarr's "unset" sentinel) is passed through as null, mirroring how
    // series.Year is not 0 ? series.Year : null already treats an unset Year.
    [Fact]
    public async Task TryAiAssistedImportAsync_SeriesRuntimeZero_PassesNullRuntimeMinutesToClassifyAsync()
    {
        // Arrange
        SetQueueCleanerConfig(BuildAiImportEnabledConfig());
        var record = BuildAiCandidateRecord() with { EpisodeId = 91707 };
        RouteManualImportSeriesAndEpisode(91707, episodeTitle: null, episodeAirDate: null, runtime: 0);
        SetupOllamaSuccess(match: true, confidence: 90);

        // Act
        await _client.TryAiAssistedImportAsync(_arrInstance, record, isPrivateDownload: false);

        // Assert
        await _ollamaClient.Received(1).ClassifyAsync(
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<IReadOnlyList<string>>(),
            Arg.Any<int?>(),
            Arg.Is<string?>((string?)null),
            Arg.Is<DateOnly?>((DateOnly?)null),
            Arg.Is<int?>((int?)null),
            Arg.Any<int?>(),
            Arg.Any<int?>(),
            Arg.Any<int?>(),
            Arg.Any<CancellationToken>());
    }

    // The fetched episode's SeasonNumber/EpisodeNumber/AbsoluteEpisodeNumber are threaded through
    // to IOllamaClient.ClassifyAsync, mirroring the X-Men-style absolute-numbering example used
    // elsewhere in this file's test data (season 4, episode 9, absolute 65).
    [Fact]
    public async Task TryAiAssistedImportAsync_EpisodeHasSeasonEpisodeAndAbsoluteNumbers_PassesThemToClassifyAsync()
    {
        // Arrange
        SetQueueCleanerConfig(BuildAiImportEnabledConfig());
        var record = BuildAiCandidateRecord() with { EpisodeId = 91707 };
        RouteManualImportSeriesAndEpisode(
            91707,
            "EPISODE 09: TITLE",
            new DateOnly(2026, 8, 11),
            seasonNumber: 4,
            episodeNumber: 9,
            absoluteEpisodeNumber: 65);
        SetupOllamaSuccess(match: true, confidence: 90);

        // Act
        await _client.TryAiAssistedImportAsync(_arrInstance, record, isPrivateDownload: false);

        // Assert
        await _ollamaClient.Received(1).ClassifyAsync(
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<IReadOnlyList<string>>(),
            Arg.Any<int?>(),
            Arg.Any<string?>(),
            Arg.Any<DateOnly?>(),
            Arg.Any<int?>(),
            4,
            9,
            65,
            Arg.Any<CancellationToken>());
    }

    // When the episode has no absolute numbering (the common non-anime case), null is passed
    // through for expectedAbsoluteEpisodeNumber specifically, not e.g. 0.
    [Fact]
    public async Task TryAiAssistedImportAsync_EpisodeAbsoluteNumberNull_PassesNullAbsoluteEpisodeNumberToClassifyAsync()
    {
        // Arrange
        SetQueueCleanerConfig(BuildAiImportEnabledConfig());
        var record = BuildAiCandidateRecord() with { EpisodeId = 91707 };
        RouteManualImportSeriesAndEpisode(
            91707,
            "EPISODE 09: TITLE",
            new DateOnly(2026, 8, 11),
            seasonNumber: 4,
            episodeNumber: 9,
            absoluteEpisodeNumber: null);
        SetupOllamaSuccess(match: true, confidence: 90);

        // Act
        await _client.TryAiAssistedImportAsync(_arrInstance, record, isPrivateDownload: false);

        // Assert
        await _ollamaClient.Received(1).ClassifyAsync(
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<IReadOnlyList<string>>(),
            Arg.Any<int?>(),
            Arg.Any<string?>(),
            Arg.Any<DateOnly?>(),
            Arg.Any<int?>(),
            Arg.Is<int?>(4),
            Arg.Is<int?>(9),
            Arg.Is<int?>((int?)null),
            Arg.Any<CancellationToken>());
    }

    #endregion

    /// <summary>
    /// Test-only extension exposing <see cref="SonarrClient.TryManualImportAsync"/> (protected)
    /// via reflection rather than subclassing. <see cref="SonarrClient.TryAiAssistedImportAsync"/>
    /// deliberately gates on <c>GetType() != typeof(SonarrClient)</c> to block WhisparrV2Client/
    /// SportarrClient (both derive from SonarrClient) from reusing its Ollama-import behaviour;
    /// a naive test subclass would trip that same guard and make every AI-import test observe
    /// AiImportOutcome.Skipped regardless of setup. Reflection keeps <c>_client</c>'s runtime type
    /// exactly <see cref="SonarrClient"/> so the guard behaves the same as it does in production.
    /// </summary>
    private static Task<bool> TryManualImportAsyncPublic(
        SonarrClient client,
        ArrInstance arrInstance,
        QueueRecord record,
        bool episodeHasFile = false,
        long? episodeFileId = null)
    {
        var method = typeof(SonarrClient).GetMethod(
            "TryManualImportAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        return (Task<bool>)method.Invoke(client, [arrInstance, record, episodeHasFile, episodeFileId])!;
    }
}

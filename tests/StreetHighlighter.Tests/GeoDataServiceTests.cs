using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using StreetHighlighter.Configuration;
using StreetHighlighter.Services;
using Xunit;

namespace StreetHighlighter.Tests;

public class GeoDataServiceTests
{
    private class FakeWebHostEnvironment : IWebHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";
        public string ApplicationName { get; set; } = "StreetHighlighter.Tests";
        public string WebRootPath { get; set; } = "";
        public IFileProvider WebRootFileProvider { get; set; } = null!;
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    private class ThrowingExternalHttpService : IExternalHttpService
    {
        public Task<HttpResponseMessage> SendAsync(
            string clientName,
            ExternalServiceOptions options,
            Func<HttpRequestMessage> requestFactory,
            CancellationToken cancellationToken)
        {
            throw new InvalidOperationException("External HTTP should not have been called on cache hit.");
        }
    }

    private sealed class RespondingExternalHttpService(Func<string, HttpResponseMessage> responseFactory)
        : IExternalHttpService
    {
        public int CallCount { get; private set; }
        public string? LastRequestBody { get; private set; }

        public async Task<HttpResponseMessage> SendAsync(
            string clientName,
            ExternalServiceOptions options,
            Func<HttpRequestMessage> requestFactory,
            CancellationToken cancellationToken)
        {
            CallCount++;
            using var request = requestFactory();
            LastRequestBody = request.Content == null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return responseFactory(clientName);
        }
    }

    [Fact]
    public async Task GetCityBoundsAsync_NegativeCacheHit_ReturnsNullWithoutCallingHttp()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sh_geo_test_{Guid.NewGuid():N}");
        try
        {
            var geoCacheDir = Path.Combine(tempDir, "Cache", "Geo");
            Directory.CreateDirectory(geoCacheDir);

            // Pre-create negative cache file for "nonexistentcity"
            var cityName = "NonExistentCity";
            using var md5 = MD5.Create();
            var hash = Convert.ToHexString(md5.ComputeHash(Encoding.UTF8.GetBytes(cityName.ToLowerInvariant())));
            var notFoundFile = Path.Combine(geoCacheDir, $"bounds_notfound_{hash}.json");
            await File.WriteAllTextAsync(notFoundFile, DateTime.UtcNow.ToString("O"));

            var env = new FakeWebHostEnvironment { ContentRootPath = tempDir };
            var options = Options.Create(new ExternalServicesOptions
            {
                Nominatim = new ExternalServiceOptions { Url = "https://example.com/nominatim" }
            });

            var service = new GeoDataService(
                new ThrowingExternalHttpService(),
                options,
                env,
                NullLogger<GeoDataService>.Instance);

            var result = await service.GetCityBoundsAsync(cityName);

            Assert.Null(result);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }
    }

    [Fact]
    public async Task GetCityInfoAsync_LegacyBoundsCache_ReturnsInputNameWithoutCallingHttp()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sh_geo_test_{Guid.NewGuid():N}");
        try
        {
            var cityName = "LegacyCity";
            var geoCacheDir = Path.Combine(tempDir, "Cache", "Geo");
            Directory.CreateDirectory(geoCacheDir);
            await File.WriteAllTextAsync(
                Path.Combine(geoCacheDir, GetBoundsCacheFileName(cityName)),
                JsonSerializer.Serialize(new GeoBounds(1, 2, 3, 4)));

            var service = new GeoDataService(
                new ThrowingExternalHttpService(),
                Options.Create(new ExternalServicesOptions()),
                new FakeWebHostEnvironment { ContentRootPath = tempDir },
                NullLogger<GeoDataService>.Instance);

            var result = await service.GetCityInfoAsync($" {cityName} ");

            Assert.NotNull(result);
            Assert.Equal(cityName, result.Name);
            Assert.Null(result.DisplayName);
            Assert.Equal(new GeoBounds(1, 2, 3, 4), result.Bounds);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }
    }

    [Fact]
    public async Task GetCityBoundsAsync_ExpiredPositiveCache_RefreshesFromNominatim()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sh_geo_test_{Guid.NewGuid():N}");
        try
        {
            var cityName = $"TtlCity-{Guid.NewGuid():N}";
            var geoCacheDir = Path.Combine(tempDir, "Cache", "Geo");
            Directory.CreateDirectory(geoCacheDir);
            var cacheFile = Path.Combine(geoCacheDir, GetBoundsCacheFileName(cityName));
            await File.WriteAllTextAsync(cacheFile, JsonSerializer.Serialize(new GeoBounds(1, 2, 3, 4)));
            File.SetLastWriteTimeUtc(cacheFile, DateTime.UtcNow.AddDays(-8));

            var http = new RespondingExternalHttpService(_ => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "[{\"class\":\"place\",\"addresstype\":\"city\",\"boundingbox\":[\"10\",\"11\",\"20\",\"21\"]}]")
            });
            var service = CreateService(tempDir, http);

            var result = await service.GetCityBoundsAsync(cityName);

            Assert.Equal(new GeoBounds(10, 20, 11, 21), result);
            Assert.Equal(1, http.CallCount);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }
    }

    [Fact]
    public async Task GetStreetGeometryAsync_ExpiredCache_RefreshesFromOverpass()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sh_geo_test_{Guid.NewGuid():N}");
        try
        {
            var cityName = $"TtlCity-{Guid.NewGuid():N}";
            var bounds = new GeoBounds(1, 3, 2, 4);
            var streets = new List<string> { "Main Street" };
            var geoCacheDir = Path.Combine(tempDir, "Cache", "Geo");
            Directory.CreateDirectory(geoCacheDir);
            var keyInput = $"{cityName.ToLowerInvariant()}_1.000,3.000,2.000,4.000_main street";
            var cacheFile = Path.Combine(geoCacheDir, $"streets_{CreateMd5(keyInput)}.json");
            await File.WriteAllTextAsync(
                cacheFile,
                JsonSerializer.Serialize(new List<GeoPath> { new([new GeoPoint(0, 0)]) }));
            File.SetLastWriteTimeUtc(cacheFile, DateTime.UtcNow.AddDays(-2));

            var http = new RespondingExternalHttpService(_ => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"elements\":[{\"geometry\":[{\"lat\":10,\"lon\":20},{\"lat\":11,\"lon\":21}]}]}")
            });
            var service = CreateService(tempDir, http);

            var result = await service.GetStreetGeometryAsync(cityName, streets, bounds);

            Assert.Single(result);
            Assert.Equal([new GeoPoint(10, 20), new GeoPoint(11, 21)], result[0].Points);
            Assert.Equal(1, http.CallCount);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }
    }

    [Fact]
    public async Task GetStreetGeometryAsync_ExactMode_UsesAnchoredRegexAndSeparateCache()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sh_geo_test_{Guid.NewGuid():N}");
        try
        {
            var http = new RespondingExternalHttpService(_ => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("{\"elements\":[]}")
            });
            var service = CreateService(tempDir, http);
            var cityName = $"ExactCity-{Guid.NewGuid():N}";
            var bounds = new GeoBounds(1, 3, 2, 4);
            var streets = new List<string> { "1-й Новый переулок" };

            await service.GetStreetGeometryAsync(cityName, streets, bounds, exactStreetNames: false);
            var containsQuery = System.Net.WebUtility.UrlDecode(http.LastRequestBody!);
            await service.GetStreetGeometryAsync(cityName, streets, bounds, exactStreetNames: true);
            var exactQuery = System.Net.WebUtility.UrlDecode(http.LastRequestBody!);

            Assert.Equal(2, http.CallCount);
            Assert.DoesNotContain("~\"^(", containsQuery);
            Assert.Contains("~\"^(", exactQuery);
            Assert.Contains(")$\",i]", exactQuery);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }
    }

    [Fact]
    public async Task GetStreetNamesAsync_ReturnsSortedUniqueOsmNamesAndUsesCache()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sh_geo_test_{Guid.NewGuid():N}");
        try
        {
            var http = new RespondingExternalHttpService(_ => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"elements\":[" +
                    "{\"tags\":{\"name\":\"улица Морозова\"}}," +
                    "{\"tags\":{\"name\":\"улица Инициативная\"}}," +
                    "{\"tags\":{\"name\":\"УЛИЦА МОРОЗОВА\"}}," +
                    "{\"tags\":{}}]}")
            });
            var service = CreateService(tempDir, http);
            var cityName = $"StreetListCity-{Guid.NewGuid():N}";
            var bounds = new GeoBounds(47.1, 38.7, 47.3, 39.0);

            var first = await service.GetStreetNamesAsync(cityName, bounds);
            var second = await service.GetStreetNamesAsync(cityName, bounds);

            Assert.Equal(["улица Инициативная", "улица Морозова"], first);
            Assert.Equal(first, second);
            Assert.Equal(1, http.CallCount);
            var query = System.Net.WebUtility.UrlDecode(http.LastRequestBody!);
            Assert.Contains("way[\"highway\"][\"name\"]", query);
            Assert.Contains("for (t[\"name\"])", query);
            Assert.Contains("make street name=_.val", query);
            Assert.Contains("out tags", query);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }
    }

    [Fact]
    public async Task GetCityInfoAsync_NominatimMetadataIsReturnedWithoutSecondRequest()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sh_geo_test_{Guid.NewGuid():N}");
        try
        {
            var http = new RespondingExternalHttpService(_ => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "[{\"class\":\"place\",\"addresstype\":\"city\",\"name\":\"Таганрог\"," +
                    "\"display_name\":\"Таганрог, Ростовская область, Россия\"," +
                    "\"boundingbox\":[\"47.1\",\"47.3\",\"38.7\",\"39.0\"]}]")
            });
            var service = CreateService(tempDir, http);
            var cityName = $"taganrog-{Guid.NewGuid():N}";

            var first = await service.GetCityInfoAsync(cityName);
            var second = await service.GetCityInfoAsync(cityName);

            Assert.NotNull(first);
            Assert.Equal("Таганрог", first.Name);
            Assert.Equal("Таганрог, Ростовская область, Россия", first.DisplayName);
            Assert.Equal(first, second);
            Assert.Equal(1, http.CallCount);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }
    }

    private static GeoDataService CreateService(string contentRoot, IExternalHttpService http)
    {
        var options = Options.Create(new ExternalServicesOptions
        {
            Nominatim = new ExternalServiceOptions { Url = "https://example.test/nominatim" },
            Overpass = new ExternalServiceOptions { Url = "https://example.test/overpass" }
        });

        return new GeoDataService(
            http,
            options,
            new FakeWebHostEnvironment { ContentRootPath = contentRoot },
            NullLogger<GeoDataService>.Instance);
    }

    private static string GetBoundsCacheFileName(string cityName)
    {
        var normalized = cityName.Trim().ToLowerInvariant();
        var safeChars = normalized.Where(char.IsAsciiLetterOrDigit).Take(24).ToArray();
        var prefix = safeChars.Length > 0 ? new string(safeChars) + "_" : string.Empty;
        return $"bounds_{prefix}{CreateMd5(normalized)}.json";
    }

    private static string CreateMd5(string input)
        => Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(input)));

    [Theory]
    [InlineData("22", true)]
    [InlineData("22а", false)]
    [InlineData("23", false)]
    public async Task Addresses_CheckHouseNumberAndCacheHitsAndMisses(string number, bool found)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var http = new RespondingExternalHttpService(_ => new HttpResponseMessage
            {
                Content = new StringContent("""
                    [{"lat":"47.22","lon":"38.89","address":{"road":"улица Чехова"}},
                     {"lat":"48","lon":"38.89","address":{"house_number":"22"}},
                     {"lat":"47.21","lon":"38.94","address":{"house_number":"22"}}]
                    """)
            });
            var service = new GeoDataService(http, Options.Create(new ExternalServicesOptions
            {
                Nominatim = new() { Url = "https://example.com/search" }
            }), new FakeWebHostEnvironment { ContentRootPath = dir.FullName }, NullLogger<GeoDataService>.Instance);
            var bounds = new GeoBounds(47.18, 38.79, 47.29, 38.97);
            GeoPoint? expected = found ? new GeoPoint(47.21, 38.94) : null;
            Assert.Equal(expected, await service.GetAddressPointAsync("Таганрог", $"улица Чехова, {number}", bounds));
            Assert.Equal(expected, await service.GetAddressPointAsync("Таганрог", $"улица  ЧЕХОВА, {number}", bounds));
            Assert.Equal(1, http.CallCount);
        }
        finally
        {
            dir.Delete(true);
        }
    }
}

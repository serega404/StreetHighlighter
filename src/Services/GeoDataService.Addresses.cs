using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace StreetHighlighter.Services;

public partial class GeoDataService
{
    private sealed record AddressCache(GeoPoint? Point);

    private static string NormalizeHouse(string number) =>
        Regex.Replace(Regex.Replace(number.ToLowerInvariant(), @"корпус|корп\.?", "к"), @"\s+", "");

    public async Task<GeoPoint?> GetAddressPointAsync(
        string cityName, string address, GeoBounds bounds, CancellationToken cancellationToken = default)
    {
        address = Regex.Replace(address.Trim(), @"\s+", " ");
        var house = Regex.Match(address,
            @"(?:,|\s)\s*(?:(?:д\.?|дом)\s*)?(?<number>\d+[а-яa-z]?(?:/\d+[а-яa-z]?)?(?:\s*(?:корпус|корп\.?|к)\s*\d+[а-яa-z]?)?)$",
            RegexOptions.IgnoreCase);
        if (!house.Success) return null;

        var number = NormalizeHouse(house.Groups["number"].Value);
        var key = CreateMd5($"{cityName.Trim()}\n{address}".ToLowerInvariant());
        var file = Path.Combine(_cacheDir, $"address_{key}.json");
        if (await ReadAddressCacheAsync(file, cancellationToken) is { } cached) return cached.Point;

        await _nominatimThrottle.WaitAsync(cancellationToken);
        try
        {
            // Another request may have populated the cache while we waited.
            if (await ReadAddressCacheAsync(file, cancellationToken) is { } hit) return hit.Point;
            var viewbox = FormattableString.Invariant($"{bounds.MinLon},{bounds.MaxLat},{bounds.MaxLon},{bounds.MinLat}");
            var endpoint = _externalServices.Nominatim;
            var separator = endpoint.Url.Contains('?') ? '&' : '?';
            var query = Uri.EscapeDataString($"{address}, {cityName}");
            var url = $"{endpoint.Url}{separator}q={query}&format=json&addressdetails=1&limit=5&viewbox={viewbox}&bounded=1";
            using var response = await _externalHttp.SendAsync(ExternalHttpClientNames.Nominatim, endpoint,
                () => new HttpRequestMessage(HttpMethod.Get, url), cancellationToken);
            if (!response.IsSuccessStatusCode)
                throw new ExternalServiceException("Nominatim", $"Server returned HTTP {(int)response.StatusCode}");

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            if (await JsonNode.ParseAsync(stream, cancellationToken: cancellationToken) is not JsonArray results)
                throw new JsonException();

            GeoPoint? point = null;
            foreach (var item in results.OfType<JsonObject>())
            {
                if (item["address"] is not JsonObject details ||
                    NormalizeHouse(details["house_number"]?.ToString() ?? "") != number ||
                    !TryGetCoordinate(item["lat"], out var lat) || !TryGetCoordinate(item["lon"], out var lon) ||
                    !double.IsFinite(lat) || !double.IsFinite(lon) ||
                    lat < bounds.MinLat || lat > bounds.MaxLat || lon < bounds.MinLon || lon > bounds.MaxLon)
                    continue;

                point = new GeoPoint(lat, lon);
                break;
            }

            await SaveJsonAtomicallyAsync(file, new AddressCache(point), "address", cancellationToken);
            return point;
        }
        catch (JsonException ex)
        {
            throw new ExternalServiceException("Nominatim", "Invalid address search response", ex);
        }
        finally
        {
            _nominatimThrottle.Release();
        }
    }

    private async Task<AddressCache?> ReadAddressCacheAsync(string file, CancellationToken token)
    {
        if (!File.Exists(file)) return null;
        try
        {
            var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(file);
            await using var stream = File.OpenRead(file);
            var entry = await JsonSerializer.DeserializeAsync<AddressCache>(stream, cancellationToken: token);
            return age < (entry?.Point == null ? TimeSpan.FromDays(1) : TimeSpan.FromDays(7)) ? entry : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            _logger.LogWarning(ex, "Unable to read address cache");
            return null;
        }
    }
}

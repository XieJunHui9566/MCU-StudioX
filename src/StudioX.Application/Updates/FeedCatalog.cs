namespace StudioX.Application.Updates;

using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

internal sealed record FeedCatalog(int Format, string Channel, long Sequence, DateTimeOffset IssuedAt,
    DateTimeOffset ExpiresAt, FeedItem[] Items);

internal sealed record FeedItem(string Version, string Platform, long Revision, string BaseHash,
    string TargetHash, string Sha256, long Size, string Notes);

internal static class FeedVerification
{
    internal const int CatalogLimit = 1024 * 1024;
    private const int PackageLimit = 130 * 1024 * 1024;
    private sealed record Envelope(byte[] Payload, byte[] Signature);

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        MaxDepth = 6,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        Converters = { new TimestampConverter() }
    };

    internal static FeedCatalog Read(byte[] raw, string publicKey)
    {
        if (raw.Length is 0 or > CatalogLimit)
        {
            throw new InvalidDataException("在线更新目录为空或超过 1 MiB。");
        }
        try
        {
            var envelope = JsonSerializer.Deserialize<Envelope>(raw, Json)
                ?? throw new InvalidDataException("在线更新目录缺少签名信封。");
            using var key = RSA.Create();
            key.ImportFromPem(publicKey);
            // 同一发行公钥可签发不同产品内容。协议前缀与原始载荷一起验签，不重排 JSON。
            byte[] signed = [.. "MCU-StudioX/online-feed/v1\n"u8, .. envelope.Payload];
            if (key.KeySize < 2048 || envelope.Signature.Length != key.KeySize / 8 ||
                !key.VerifyData(signed, envelope.Signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss))

            {
                throw new InvalidDataException("在线更新目录签名验证失败。");
            }
            var catalog = JsonSerializer.Deserialize<FeedCatalog>(envelope.Payload, Json)
                ?? throw new InvalidDataException("在线更新目录缺少内容。");
            if (catalog.Format != 1 || catalog.Channel != "preview" || catalog.Sequence < 1 || catalog.Items.Length > 256)

            {
                throw new InvalidDataException("在线更新目录版本、频道、序号或条目数量无效。");
            }
            var now = DateTimeOffset.UtcNow;
            if (catalog.IssuedAt > now || catalog.ExpiresAt <= now ||
                catalog.ExpiresAt - catalog.IssuedAt > TimeSpan.FromDays(45))

            {
                throw new InvalidDataException("在线更新目录尚未生效、已过期或有效期超过 45 天。请检查系统时间。");
            }
            var seen = new HashSet<(string, string, string)>();
            foreach (var item in catalog.Items)
            {
                ValidateItem(item);
                if (!seen.Add((item.Version, item.Platform, item.BaseHash)))

                {
                    throw new InvalidDataException("在线更新目录为同一版本和平台重复声明了更新基线。");
                }
            }
            return catalog;
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("在线更新目录格式错误。" + error.Message, error);
        }
        catch (CryptographicException error)
        {
            throw new InvalidDataException("在线更新目录无法验签。" + error.Message, error);
        }
    }

    internal static bool IsDigest(string value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);

    internal static void ValidateItem(FeedItem item)
    {
        if (item is null || !Version.TryParse(item.Version, out var version) || version.Revision < 0 ||
            version.ToString() != item.Version || item.Platform != "win-x64" || item.Revision < 1 ||
            !IsDigest(item.BaseHash) || !IsDigest(item.TargetHash) || item.BaseHash == item.TargetHash ||
            !IsDigest(item.Sha256) || item.Size is < 1 or > PackageLimit ||
            item.Notes is null or { Length: > 4096 } || item.Notes.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')))

        {
            throw new InvalidDataException("在线更新条目的版本、平台、修订号、摘要、大小或说明无效。");
        }
    }

    // 不能让同一份签名目录在不同机器上按本地时区解释。
    private sealed class TimestampConverter : JsonConverter<DateTimeOffset>
    {
        public override DateTimeOffset Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.String || !reader.TryGetDateTimeOffset(out var result) ||
                reader.GetString() is not { } value ||
                !(value.EndsWith('Z') || value.Length >= 6 && value[^6] is '+' or '-' && value[^3] == ':'))

            {
                throw new JsonException("更新目录中的时间需要带有明确时区。");
            }
            return result;
        }

        public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value);
    }
}

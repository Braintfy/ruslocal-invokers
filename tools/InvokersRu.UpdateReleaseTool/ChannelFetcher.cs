using InvokersRu.Core.Updates;
using System;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace InvokersRu.UpdateReleaseTool
{
    /// <summary>
    /// Downloads the current public channel head, verifies it with the key pinned in
    /// config/signed-update-channel.v1.json and exports the authenticated catalog and
    /// compatibility array for the next release. Expired heads are accepted here on
    /// purpose: renewing an expired head is exactly what the maintainer needs to do.
    /// </summary>
    internal static class ChannelFetcher
    {
        private const string ReleasePrefix = "https://github.com/Braintfy/ruslocal-invokers/releases/download/";

        public static void Fetch(string repositoryRoot, string outputDirectory, string patcherVersion)
        {
            string root = Path.GetFullPath(repositoryRoot);
            string output = Path.GetFullPath(outputDirectory);
            if (Directory.Exists(output) || File.Exists(output))
            {
                throw new IOException("Output directory must not exist yet: " + output);
            }

            SignedUpdateChannelConfig channel = SignedUpdateChannelConfig.Parse(
                File.ReadAllBytes(Path.Combine(root, "config", "signed-update-channel.v1.json")));
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("InvokersRu-release-tool");

            byte[] envelope = Download(http, channel.EnvelopeUrl, SignedUpdateLimits.MaxEnvelopeBytes);
            VerifiedSignedUpdate verified = SignedUpdateVerifier.Verify(
                envelope,
                channel.PublicKeySubjectPublicKeyInfo,
                channel.KeyId,
                new SignedUpdateVerificationContext(
                    DateTimeOffset.UtcNow,
                    patcherVersion,
                    highestAcceptedSequence: 0,
                    highestAcceptedPayloadSha256: null,
                    allowExpiredCachedManifest: true));

            VerifiedSignedUpdateCatalog catalog = verified.Manifest.Catalog;
            if (!catalog.Url.StartsWith(ReleasePrefix, StringComparison.Ordinal))
            {
                throw new InvalidDataException("Catalog URL is outside the fixed release origin.");
            }

            byte[] compressed = Download(http, catalog.Url, SignedUpdateLimits.MaxCompressedCatalogBytes);
            if (compressed.LongLength != catalog.CompressedBytes || !HashEquals(compressed, catalog.CompressedSha256))
            {
                throw new InvalidDataException("Downloaded catalog differs from the signed manifest.");
            }

            byte[] plain;
            using (var input = new MemoryStream(compressed, writable: false))
            using (var brotli = new BrotliStream(input, CompressionMode.Decompress))
            using (var buffer = new MemoryStream())
            {
                brotli.CopyTo(buffer);
                plain = buffer.ToArray();
            }

            if (plain.LongLength != catalog.UncompressedBytes || !HashEquals(plain, catalog.UncompressedSha256))
            {
                throw new InvalidDataException("Decompressed catalog differs from the signed manifest.");
            }

            byte[] payload = Convert.FromBase64String(verified.Envelope.PayloadBase64);
            string compatibility;
            using (JsonDocument document = JsonDocument.Parse(payload))
            {
                compatibility = document.RootElement.GetProperty("compatibility").GetRawText();
            }

            Directory.CreateDirectory(output);
            File.WriteAllBytes(Path.Combine(output, "update-envelope.json"), envelope);
            File.WriteAllBytes(Path.Combine(output, "update-manifest.payload.json"), payload);
            File.WriteAllBytes(Path.Combine(output, "ru_RU.jsonl"), plain);
            File.WriteAllText(Path.Combine(output, "compatibility.json"), compatibility + "\n", new UTF8Encoding(false));
            var summary = new
            {
                verified = true,
                sequence = verified.Manifest.Sequence,
                release_id = verified.Manifest.ReleaseId,
                issued_utc = verified.Manifest.IssuedUtc,
                expires_utc = verified.Manifest.ExpiresUtc,
                expired = verified.IsExpired,
                envelope_sha256 = Convert.ToHexString(SHA256.HashData(envelope)),
                payload_sha256 = verified.PayloadSha256,
                catalog_sha256 = catalog.UncompressedSha256,
                record_count = catalog.RecordCount,
                translation_policy = catalog.TranslationPolicy,
                minimum_patcher_version = verified.Manifest.Patcher.MinimumVersion,
                latest_patcher_version = verified.Manifest.Patcher.LatestVersion,
                compatibility_profiles = verified.Manifest.Compatibility.Count,
            };
            string json = JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(Path.Combine(output, "channel-head.json"), json + "\n", new UTF8Encoding(false));
            Console.WriteLine(json);
        }

        private static byte[] Download(HttpClient http, string url, long limit)
        {
            using HttpResponseMessage response = http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();
            response.EnsureSuccessStatusCode();
            using Stream stream = response.Content.ReadAsStream();
            using var buffer = new MemoryStream();
            byte[] chunk = new byte[81920];
            int read;
            while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
            {
                if (buffer.Length + read > limit) throw new InvalidDataException("Download exceeds its size limit: " + url);
                buffer.Write(chunk, 0, read);
            }

            return buffer.ToArray();
        }

        private static bool HashEquals(byte[] data, string expectedHex)
        {
            return string.Equals(Convert.ToHexString(SHA256.HashData(data)), expectedHex, StringComparison.OrdinalIgnoreCase);
        }
    }
}

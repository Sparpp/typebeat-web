using Amazon.Runtime;
using Amazon.S3;

namespace Typebeat.Web.Storage;

/// <summary>
/// The S3 client for a Cloudflare R2 account. The SDK's CRC32 checksum trailers are set to
/// WHEN_REQUIRED on both directions, because R2 rejects the trailer the 2025 SDKs started sending
/// by default; uploads must also set <c>UseChunkEncoding = false</c> (the payload is signed whole).
/// </summary>
public static class R2Client
{
    public static IAmazonS3 Create(string endpoint, string accessKeyId, string secretAccessKey)
        => new AmazonS3Client(
            new BasicAWSCredentials(accessKeyId, secretAccessKey),
            new AmazonS3Config
            {
                ServiceURL = endpoint,
                ForcePathStyle = true,
                AuthenticationRegion = "auto",
                RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
                ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
            });
}

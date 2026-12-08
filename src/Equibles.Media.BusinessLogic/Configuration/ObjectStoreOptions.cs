namespace Equibles.Media.BusinessLogic.Configuration;

/// <summary>
/// Bound from "FileStorage:ObjectStore". When <see cref="Enabled"/>, the content-addressed store
/// keeps its bytes in an S3-compatible bucket instead of under <see cref="FileStorageOptions.RootPath"/>:
/// an object's key is the row's <c>RelativePath</c> and its bytes are exactly the stored file's,
/// so a bucket filled from a copy of the root serves the same rows.
/// </summary>
public class ObjectStoreOptions
{
    /// <summary>Keep the store's bytes in the bucket. Every host of a deployment must agree.</summary>
    public bool Enabled { get; set; }

    /// <summary>Endpoint of an S3-compatible service, e.g. "https://s3.example.com". Empty means AWS S3 in <see cref="Region"/>.</summary>
    public string ServiceUrl { get; set; }

    public string Region { get; set; }

    public string Bucket { get; set; }

    public string AccessKey { get; set; }

    public string SecretKey { get; set; }

    /// <summary>Optional prefix put before every key, e.g. "media/".</summary>
    public string KeyPrefix { get; set; }

    /// <summary>Address the bucket in the path, which every S3-compatible service accepts.</summary>
    public bool ForcePathStyle { get; set; } = true;

    /// <summary>Uploads one batch runs at once.</summary>
    public int MaxConcurrentUploads { get; set; } = 8;

    /// <summary>Longest one request may take, a large upload included.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Longest a request with no body to move may take, its retries included: a lookup, a listing
    /// page, a removal, or the wait for a download's first reply. Raise it for a service whose
    /// listing pages are slow.
    /// </summary>
    public TimeSpan LookupTimeout { get; set; } = TimeSpan.FromMinutes(1);
}

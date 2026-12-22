using System.Security.Cryptography;
using System.Text.Json;
using Freeside.Core.Messaging;
using Freeside.Core.Persistence;
using Freeside.Core.Uploads;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Uploads;

/// <summary>
/// The first check on a committed upload (#105; project.md §5): reads it once from quarantine to
/// hash it and find its type by content, then applies the OS allowlist and the size limits. A
/// pass moves it to <see cref="UploadState.Scanning"/>; a failure rejects it with a reason the
/// developer can act on, deletes the blob, and counts towards review.
/// </summary>
public sealed class UploadChecks(
    FreesideDbContext db,
    IUnitOfWork unitOfWork,
    IOutbox outbox,
    BuildUploads uploads,
    UploadReviews reviews,
    IServiceProvider services,
    IOptionsMonitor<UploadOptions> options,
    TimeProvider time)
{
    public const string CheckedMessageType = "build-upload.checked";

    public async Task CheckAsync(Guid uploadId, CancellationToken cancellationToken = default)
    {
        var upload = await db.BuildUploads.SingleOrDefaultAsync(u => u.Id == uploadId, cancellationToken).ConfigureAwait(false);
        if (upload is not { State: UploadState.Uploaded } || services.GetService<IQuarantineStore>() is not { } store)
        {
            // Already past this step, or uploads are off here: nothing to do.
            return;
        }

        var settings = options.CurrentValue;
        FileFacts facts;
        await using (var stream = await store.OpenReadAsync(upload.BlobName, cancellationToken).ConfigureAwait(false))
        {
            facts = await ReadAsync(stream, settings.MaxFileBytes, cancellationToken).ConfigureAwait(false);
        }

        var problem =
            facts.Size > settings.MaxFileBytes ? $"The file is larger than the {settings.MaxFileBytes / (1024 * 1024 * 1024)} GiB limit."
            : facts.Size != upload.DeclaredSize ? $"The file is {facts.Size} bytes, not the {upload.DeclaredSize} declared."
            : facts.Kind is null || !FileTypes.Allowed[upload.Os].Contains(facts.Kind)
                ? $"This is {FileTypes.Describe(facts.Kind)}, which isn't accepted for {upload.Os}. Upload an installer or archive for {upload.Os} (checked by content, not the file name)."
            : null;

        if (problem is not null)
        {
            await uploads.RejectAsync(upload, problem, "system", violation: true, cancellationToken).ConfigureAwait(false);
            await store.DeleteAsync(upload.BlobName, cancellationToken).ConfigureAwait(false);
            await reviews.ConsiderAsync(upload.DeveloperId, cancellationToken).ConfigureAwait(false);
            return;
        }

        await unitOfWork.ExecuteAsync(
            async ct =>
            {
                upload.MarkChecked(facts.Sha256, facts.Kind!, time.GetUtcNow());
                await services.GetRequiredService<Core.Ledger.ILedgerWriter>()
                    .AppendAsync(uploads.Entry(upload, "build-upload.state", UploadState.Uploaded, $"{FileTypes.Describe(facts.Kind)}, sha256 {facts.Sha256}", "system"), ct).ConfigureAwait(false);
                outbox.Add(CheckedMessageType, JsonSerializer.Serialize(new BuildUploads.Uploaded(upload.Id)), $"upload-{upload.Id:N}");
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>One pass over the bytes: SHA-256, size, and the head and tail type detection needs. Stops counting past <paramref name="limit"/>.</summary>
    internal static async Task<FileFacts> ReadAsync(Stream stream, long limit, CancellationToken cancellationToken)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var head = new byte[FileTypes.HeadBytes];
        var headLength = 0;
        var tail = new byte[FileTypes.TailBytes];
        var tailLength = 0;
        long size = 0;
        var buffer = new byte[1024 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            var chunk = buffer.AsSpan(0, read);
            sha.AppendData(chunk);
            if (headLength < head.Length)
            {
                var take = Math.Min(head.Length - headLength, read);
                chunk[..take].CopyTo(head.AsSpan(headLength));
                headLength += take;
            }

            // Keep the last TailBytes seen.
            if (read >= tail.Length)
            {
                chunk[^tail.Length..].CopyTo(tail);
                tailLength = tail.Length;
            }
            else
            {
                var keep = Math.Min(tailLength, tail.Length - read);
                tail.AsSpan(tailLength - keep, keep).CopyTo(tail);
                chunk.CopyTo(tail.AsSpan(keep));
                tailLength = keep + read;
            }

            size += read;
            if (size > limit)
            {
                return new FileFacts(size, "", null);
            }
        }

        var hash = Convert.ToHexStringLower(sha.GetHashAndReset());
        return new FileFacts(size, hash, FileTypes.Detect(head.AsSpan(0, headLength), tail.AsSpan(0, tailLength)));
    }

    internal sealed record FileFacts(long Size, string Sha256, string? Kind);
}

/// <summary>Runs <see cref="UploadChecks"/> when an upload is committed.</summary>
internal sealed class UploadCheckHandler(UploadChecks checks) : IOutboxHandler
{
    public string MessageType => BuildUploads.UploadedMessageType;

    public Task HandleAsync(WorkItem message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var uploaded = JsonSerializer.Deserialize<BuildUploads.Uploaded>(message.Payload) ?? throw new InvalidOperationException("Empty upload message.");
        return checks.CheckAsync(uploaded.UploadId, cancellationToken);
    }
}

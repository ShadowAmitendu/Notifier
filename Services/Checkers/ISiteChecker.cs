using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Notifier.Models;

namespace Notifier.Services.Checkers
{
    public sealed class SiteCheckOutput
    {
        public bool IsError { get; init; }
        public bool IsNotModified { get; init; }
        public bool IsTransientError { get; init; }
        public int? StatusCode { get; init; }
        public TimeSpan? RetryAfter { get; init; }
        public string ErrorMessage { get; init; } = string.Empty;
        public string NormalizedText { get; init; } = string.Empty;
        public string ContentHash { get; init; } = string.Empty;
        public List<SiteItem> Items { get; init; } = new();
        public string? ETag { get; init; }
        public string? LastModified { get; init; }

        public static SiteCheckOutput Failure(
            string errorMessage,
            bool isTransient = false,
            int? statusCode = null,
            TimeSpan? retryAfter = null) => new()
            {
                IsError = true,
                IsTransientError = isTransient,
                StatusCode = statusCode,
                RetryAfter = retryAfter,
                ErrorMessage = errorMessage
            };

        public static SiteCheckOutput NotModified(string? eTag, string? lastModified) => new()
        {
            IsNotModified = true,
            StatusCode = 304,
            ETag = eTag,
            LastModified = lastModified
        };
    }

    public interface ISiteChecker
    {
        CheckMode Mode { get; }
        Task<SiteCheckOutput> CheckAsync(SiteEntry site, SiteState? previousState, CancellationToken cancellationToken = default);
    }
}

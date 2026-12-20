using System.Collections.Specialized;
using AutopilotMonitor.Functions.Helpers;

namespace AutopilotMonitor.Functions.Pagination
{
    /// <summary>
    /// <c>pageSize</c> and <c>continuation</c> of a list route that takes no other paging argument.
    /// An invalid <c>pageSize</c> sets <see cref="Error"/> and keeps the route's default page size.
    /// </summary>
    public sealed class PageQuery
    {
        public int PageSize { get; init; }
        public string? Continuation { get; init; }
        public string? Error { get; init; }

        public static PageQuery Parse(NameValueCollection? query, int defaultPageSize)
        {
            if (!QueryParams.TryPageSize(query?["pageSize"], out var pageSize, out var error))
                return new PageQuery { PageSize = defaultPageSize, Error = error };

            var continuation = query?["continuation"];
            return new PageQuery
            {
                PageSize = pageSize ?? defaultPageSize,
                Continuation = string.IsNullOrEmpty(continuation) ? null : continuation,
            };
        }
    }
}

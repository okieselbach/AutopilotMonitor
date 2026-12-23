using System.Net;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Pagination;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Pagination;
using Azure;
using Azure.Data.Tables;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Functions.Raw
{
    public class TableQueryFunction
    {
        private readonly ILogger<TableQueryFunction> _logger;
        private readonly TableStorageService _storage;
        private readonly DetectionOptOutService _optOut;

        // Tables that must never be exposed: Constants.TableNames.CredentialBearing (push endpoints
        // + key material + hashed secrets — together with the VAPID key a send capability for
        // somebody's phone — and bootstrap codes, whose row key is the credential). This surface feeds
        // AI-assistant transcripts via MCP query_table. A table that only has secret columns stays
        // readable with those hidden (StoredSecrets.InRow). PushChannelRoutingTests pins the set.
        internal static readonly HashSet<string> _blacklistedTables =
            new(Constants.TableNames.CredentialBearing, StringComparer.OrdinalIgnoreCase);

        public TableQueryFunction(ILogger<TableQueryFunction> logger, TableStorageService storage, DetectionOptOutService optOut)
        {
            _logger = logger;
            _storage = storage;
            _optOut = optOut;
        }

        /// <summary>
        /// GET /api/global/raw/tables — List all available table names
        /// </summary>
        [Function("ListRawTables")]
        public async Task<HttpResponseData> ListTables(
            [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "global/raw/tables")] HttpRequestData req,
            FunctionContext context)
        {
            // Authorization is the catalog (GlobalAdminOnly) + PolicyEnforcementMiddleware; in-body re-check
            // so a middleware regression can never expose the raw table surface.
            if (await RawGlobalAdminGate.DenyUnlessGlobalAdminAsync(req, context) is { } denied)
                return denied;

            try
            {
                var tables = Constants.TableNames.All
                    .Where(t => !_blacklistedTables.Contains(t))
                    .OrderBy(t => t)
                    .ToList();

                var response = req.CreateResponse(HttpStatusCode.OK);
                await response.WriteAsJsonAsync(new ListRawTablesResponse { Count = tables.Count, Tables = tables });
                return response;
            }
            catch (Exception ex)
            {
                return await req.InternalServerErrorAsync(_logger, ex, "List tables");
            }
        }

        /// <summary>
        /// GET /api/global/raw/tables/{tableName} — Query any table directly
        /// Query params: partitionKey, rowKeyPrefix, filter, fields, pageSize, continuation
        /// </summary>
        [Function("QueryRawTable")]
        public async Task<HttpResponseData> QueryTable(
            [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "global/raw/tables/{tableName}")] HttpRequestData req,
            string tableName,
            FunctionContext context)
        {
            // Authorization is the catalog (GlobalAdminOnly) + PolicyEnforcementMiddleware; in-body re-check
            // so a middleware regression can never turn this into a dump of every table.
            if (await RawGlobalAdminGate.DenyUnlessGlobalAdminAsync(req, context) is { } denied)
                return denied;

            try
            {
                // Validate table name
                if (!Constants.TableNames.All.Contains(tableName) &&
                    !Constants.TableNames.All.Any(t => t.Equals(tableName, StringComparison.OrdinalIgnoreCase)))
                {
                    return await req.NotFoundAsync(
                        $"Table '{tableName}' not found",
                        hint: "The same request without a table name lists the tables.");
                }

                if (_blacklistedTables.Contains(tableName))
                {
                    return await req.ForbiddenAsync($"Table '{tableName}' is not accessible");
                }

                // Resolve actual table name (case-insensitive match)
                var actualTableName = Constants.TableNames.All
                    .First(t => t.Equals(tableName, StringComparison.OrdinalIgnoreCase));

                var query = req.Query;
                var partitionKey = query["partitionKey"];
                var rowKeyPrefix = query["rowKeyPrefix"];
                var filter = query["filter"];
                var fields = query["fields"];

                var pagination = RawTablePagination.ParsePagination(query);
                if (pagination.Error != null)
                {
                    return await req.BadRequestAsync(pagination.Error);
                }

                // Build OData filter
                var oDataFilter = BuildFilter(partitionKey, rowKeyPrefix, filter);

                var callerTenantId = TenantHelper.GetTenantId(req);

                string? azureToken = null;
                if (pagination.Continuation != null)
                {
                    if (!RawTablePagination.TryAcceptContinuation(
                            pagination.Continuation, callerTenantId, actualTableName,
                            partitionKey, rowKeyPrefix, filter,
                            out azureToken, out var rejectReason))
                    {
                        _logger.LogWarning("QueryRawTable: continuation rejected ({Reason})", rejectReason);
                        return await req.BadRequestAsync($"Invalid continuation token ({rejectReason}). Restart pagination from the first page.");
                    }
                }

                var tableClient = _storage.GetTableClient(actualTableName);
                var (rawEntities, nextRawToken) = await AzureTablesPaginator.FetchPageAsync<TableEntity>(
                    client: tableClient,
                    filter: oDataFilter,
                    pageSize: pagination.PageSize,
                    continuation: azureToken);

                // Detection-improvement opt-out: an opted-out tenant's rows leave the page unless the
                // partition key names that tenant or one of its sessions (the explicit support read).
                var hidden = await _optOut.HiddenTenantsAsync(req, IdNamedBy(partitionKey));
                var visible = rawEntities.Where(e => !IsHiddenRow(e, hidden));

                // fields= is not part of the continuation fingerprint; BuildNextLink echoes it, so a
                // follow-up page keeps the projection.
                var entities = RawEntityProjection.Project(
                    visible.Select(e => StoredSecrets.InRow(actualTableName, RawEntityProjection.ToDictionary(e))), fields);

                string? nextLink = null;
                if (!string.IsNullOrEmpty(nextRawToken))
                {
                    var fp = RawTablePagination.Fingerprint(
                        callerTenantId, actualTableName, partitionKey, rowKeyPrefix, filter);
                    var wireToken = ContinuationToken.Encode(nextRawToken!, callerTenantId, fp);
                    nextLink = RawTablePagination.BuildNextLink(actualTableName, pagination.PageSize, wireToken, query);
                }

                var response = req.CreateResponse(HttpStatusCode.OK);
                await response.WriteAsJsonAsync(new QueryRawTableResponse
                {
                    Table = actualTableName,
                    Count = entities.Count,
                    Entities = entities,
                    NextLink = nextLink,
                });
                return response;
            }
            catch (RequestFailedException rfe) when (rfe.Status is 400 or 501)
            {
                // A malformed $filter / bad query input is a caller error, not a
                // server crash — Azure Table Storage returns 400, and 501 for a filter it parses but
                // does not support, such as an unquoted value, which it reads as a second column.
                // Surface it as 400 with the actionable message so the caller fixes the filter,
                // instead of the generic 500 ("retry / contact an operator").
                _logger.LogInformation(rfe, "QueryRawTable: invalid query for table '{TableName}'", tableName);
                return await req.BadRequestAsync(
                    $"Invalid query parameters (filter / partitionKey / rowKeyPrefix): {ResponseHelper.FirstLine(rfe.Message)}",
                    hint: rfe.Status == 501
                        ? "Table Storage does not support this filter. Put text values in single quotes: Status eq 'Failed', not Status eq Failed."
                        : "Check the OData filter syntax and that the column names exist.");
            }
            catch (RequestFailedException rfe)
            {
                return await req.InternalServerErrorAsync(_logger, rfe, $"Query table '{tableName}'");
            }
            catch (Exception ex)
            {
                return await req.InternalServerErrorAsync(_logger, ex, $"Query table '{tableName}'");
            }
        }

        private static string? BuildFilter(string? partitionKey, string? rowKeyPrefix, string? customFilter)
        {
            var parts = new List<string>();

            if (!string.IsNullOrEmpty(partitionKey))
                parts.Add($"PartitionKey eq '{SanitizeOData(partitionKey)}'");

            if (!string.IsNullOrEmpty(rowKeyPrefix))
            {
                var sanitized = SanitizeOData(rowKeyPrefix);
                parts.Add($"RowKey ge '{sanitized}' and RowKey lt '{sanitized}~'");
            }

            if (!string.IsNullOrEmpty(customFilter))
            {
                // WARNING: This custom filter is passed through with minimal sanitization.
                // This is acceptable because this endpoint requires admin JWT auth,
                // but a proper OData filter allowlist should be considered in a future iteration.
                var sanitizedFilter = customFilter
                    .Replace(";", "")
                    .Replace("--", "");
                parts.Add($"({sanitizedFilter})");
            }

            return parts.Count > 0 ? string.Join(" and ", parts) : null;
        }

        private static string SanitizeOData(string value) => ODataSanitizer.EscapeValue(value);

        /// <summary>
        /// The tenant or session id a partition key names: the key itself or its <c>{id}_</c> prefix when
        /// that is a GUID; null for fixed partitions such as <c>reports</c> or <c>global</c>.
        /// </summary>
        internal static string? IdNamedBy(string? partitionKey)
        {
            if (string.IsNullOrEmpty(partitionKey)) return null;
            var underscore = partitionKey.IndexOf('_');
            var head = underscore > 0 ? partitionKey[..underscore] : partitionKey;
            return Guid.TryParse(head, out _) ? head : null;
        }

        /// <summary>
        /// True when a row belongs to a hidden tenant by any of the table key shapes: a TenantId column,
        /// PartitionKey = tenant, a <c>{tenant}_…</c> composite PartitionKey, or RowKey = tenant.
        /// </summary>
        internal static bool IsHiddenRow(TableEntity row, IReadOnlySet<string> hidden)
        {
            if (hidden.Count == 0) return false;
            if (row.TryGetValue("TenantId", out var tenantColumn) && tenantColumn is string tenantId
                && DetectionOptOutService.IsHidden(hidden, tenantId))
                return true;
            var pk = row.PartitionKey ?? string.Empty;
            var underscore = pk.IndexOf('_');
            return DetectionOptOutService.IsHidden(hidden, pk)
                || (underscore > 0 && DetectionOptOutService.IsHidden(hidden, pk[..underscore]))
                || DetectionOptOutService.IsHidden(hidden, row.RowKey);
        }
    }
}

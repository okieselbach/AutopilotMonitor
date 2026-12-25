using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Models.Deletion;

namespace AutopilotMonitor.Functions.Services.Deletion
{
    /// <summary>
    /// Writes a <see cref="DeletionManifest"/> as JSON one row at a time, so the memory it needs is
    /// one row plus <see cref="DrainThresholdBytes"/>, whatever the size of the session.
    /// <para>
    /// The document is the one <see cref="DeletionManifestJson.SerializerOptions"/> produces, except
    /// for the order of its properties: what is only known at the end (<c>rowCount</c> of a step,
    /// <c>preflightCounts</c>, <c>schemaHash</c>) follows the rows.
    /// </para>
    /// </summary>
    internal sealed class DeletionManifestJsonWriter : IDisposable
    {
        private const int DrainThresholdBytes = 64 * 1024;

        // Managed cost of a row dump beyond its JSON: the dictionary, and per column the name, the
        // value object and the parsed element.
        private const int InMemoryBytesPerRow = 400;
        private const int InMemoryBytesPerColumn = 400;

        private readonly Stream _output;
        private readonly DeletionManifest _manifest;
        private readonly long? _keepAllRowsBudget;
        private readonly ArrayBufferWriter<byte> _buffer = new ArrayBufferWriter<byte>(2 * DrainThresholdBytes);
        private readonly Utf8JsonWriter _json;
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private readonly Dictionary<string, List<DeletionRowKeySample>> _sampleKeys = new(StringComparer.Ordinal);
        private long _drainedBytes;
        private long _keptRowsOverhead;
        private DeletionStep? _step;
        private List<DeletionRowKeySample> _stepSample = new();

        /// <param name="output">Receives the UTF-8 JSON.</param>
        /// <param name="header">The manifest without steps. Steps and counts are added while they are written.</param>
        /// <param name="keepAllRowsBudget">
        /// Null keeps only the rows an outline carries. A value keeps every row on the manifest and
        /// throws <see cref="DeletionManifestTooLargeException"/> once they would use more bytes.
        /// </param>
        public DeletionManifestJsonWriter(Stream output, DeletionManifest header, long? keepAllRowsBudget)
        {
            _output = output;
            _manifest = header;
            _keepAllRowsBudget = keepAllRowsBudget;
            _json = new Utf8JsonWriter(_buffer);

            _json.WriteStartObject();
            WriteProperties(header, "steps", "preflightCounts", "schemaHash");
            _json.WriteStartArray("steps");
        }

        /// <summary>Starts a step; its rows follow with <see cref="WriteRowAsync"/>.</summary>
        public void BeginStep(DeletionStep step)
        {
            _step = step;
            _stepSample = new List<DeletionRowKeySample>();
            _manifest.Steps.Add(step);

            _json.WriteStartObject();
            WriteProperties(step, "rowCount", "rows");
            _json.WriteStartArray("rows");
        }

        public async Task WriteRowAsync(DeletionRowDump row, CancellationToken cancellationToken)
        {
            var step = _step!;
            JsonSerializer.Serialize(_json, row, DeletionManifestJson.SerializerOptions);
            step.RowCount++;
            if (_stepSample.Count < DeletionManifestOutline.SampleKeysPerTable)
            {
                _stepSample.Add(new DeletionRowKeySample { Pk = row.Pk, Rk = row.Rk });
            }

            if (_keepAllRowsBudget is long budget)
            {
                _keptRowsOverhead += InMemoryBytesPerRow + (long)InMemoryBytesPerColumn * row.Props.Count;
                if (_keptRowsOverhead + _json.BytesCommitted + _json.BytesPending > budget)
                {
                    throw new DeletionManifestTooLargeException(_manifest.TenantId, _manifest.SessionId, budget);
                }
                step.Rows.Add(row);
            }
            else if (DeletionManifestOutline.KeepsRows(step.Class))
            {
                step.Rows.Add(row);
            }

            if (_buffer.WrittenCount + _json.BytesPending >= DrainThresholdBytes)
            {
                await DrainAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public async Task EndStepAsync(CancellationToken cancellationToken)
        {
            var step = _step!;
            _json.WriteEndArray();
            _json.WriteNumber("rowCount", step.RowCount);
            _json.WriteEndObject();
            if (_stepSample.Count > 0) _sampleKeys[DeletionManifestOutline.SampleKeyOf(step)] = _stepSample;
            _step = null;
            await DrainAsync(cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Closes the document. <see cref="DeletionManifest.SchemaHash"/> is the SHA-256 of every
        /// byte before that property, so it covers the manifest id, all rows and all counts.
        /// </summary>
        public async Task<DeletionManifestOutline> CompleteAsync(
            Dictionary<string, int> preflightCounts, CancellationToken cancellationToken)
        {
            _manifest.PreflightCounts = preflightCounts;
            _json.WriteEndArray();
            _json.WritePropertyName("preflightCounts");
            JsonSerializer.Serialize(_json, preflightCounts, DeletionManifestJson.SerializerOptions);
            await DrainAsync(cancellationToken).ConfigureAwait(false);

            _manifest.SchemaHash = "sha256:" + Convert.ToHexString(_hash.GetCurrentHash()).ToLowerInvariant();
            _json.WriteString("schemaHash", _manifest.SchemaHash);
            _json.WriteEndObject();
            await DrainAsync(cancellationToken).ConfigureAwait(false);

            return new DeletionManifestOutline(
                _manifest, _sampleKeys, _drainedBytes,
                Convert.ToHexString(_hash.GetHashAndReset()).ToLowerInvariant());
        }

        public void Dispose()
        {
            _json.Dispose();
            _hash.Dispose();
        }

        /// <summary>Writes every property of <paramref name="value"/> that is not deferred into the open object.</summary>
        private void WriteProperties<T>(T value, params string[] deferred)
        {
            var node = JsonSerializer.SerializeToNode(value, DeletionManifestJson.SerializerOptions)!.AsObject();
            foreach (var (name, property) in node)
            {
                if (Array.IndexOf(deferred, name) >= 0) continue;
                _json.WritePropertyName(name);
                if (property == null) _json.WriteNullValue();
                else property.WriteTo(_json);
            }
        }

        private async Task DrainAsync(CancellationToken cancellationToken)
        {
            _json.Flush();
            _hash.AppendData(_buffer.WrittenSpan);
            _drainedBytes += _buffer.WrittenCount;
            await _output.WriteAsync(_buffer.WrittenMemory, cancellationToken).ConfigureAwait(false);
            _buffer.ResetWrittenCount();
        }
    }
}

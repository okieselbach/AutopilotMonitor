using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Models.Deletion;

namespace AutopilotMonitor.Functions.Services.Deletion
{
    /// <summary>
    /// Reads the JSON of a stored <see cref="DeletionManifest"/> without ever holding all of it: one
    /// pass verifies the document and yields its <see cref="DeletionManifestOutline"/>, further
    /// passes yield the rows of one step in bounded batches. Reads both what
    /// <see cref="DeletionManifestJsonWriter"/> writes and what the serializer wrote before it (the
    /// property order differs). A document that does not hold what it states is an
    /// <see cref="InvalidDataException"/>.
    /// </summary>
    internal static class DeletionManifestJsonReader
    {
        // A step that keeps its rows in the outline addresses one key (two for the tombstone).
        private const int MaxRowsKept = 16;

        /// <summary>Reads the whole document, hashes it and checks every step's row count.</summary>
        public static async Task<DeletionManifestOutline> ReadOutlineAsync(Stream utf8Json, CancellationToken cancellationToken)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var cursor = new Cursor(utf8Json, hash);
            var header = new JsonObject();
            var steps = new List<DeletionStep>();
            var sampleKeys = new Dictionary<string, List<DeletionRowKeySample>>(StringComparer.Ordinal);

            await cursor.ExpectAsync(JsonTokenType.StartObject, cancellationToken).ConfigureAwait(false);
            while (await cursor.ReadPropertyAsync(cancellationToken).ConfigureAwait(false) is { } property)
            {
                if (property != "steps")
                {
                    header[property] = await cursor.ReadValueAsync<JsonNode>(cancellationToken).ConfigureAwait(false);
                    continue;
                }

                await cursor.ExpectAsync(JsonTokenType.StartArray, cancellationToken).ConfigureAwait(false);
                while (await cursor.ReadAsync(cancellationToken).ConfigureAwait(false) == JsonTokenType.StartObject)
                {
                    steps.Add(await ReadStepOutlineAsync(cursor, sampleKeys, cancellationToken).ConfigureAwait(false));
                }
            }
            await cursor.ReadToEndAsync(cancellationToken).ConfigureAwait(false);

            var manifest = Convert<DeletionManifest>(header);
            manifest.Steps = steps;
            return new DeletionManifestOutline(
                manifest, sampleKeys, cursor.BytesRead,
                System.Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant());
        }

        /// <summary>
        /// The rows of the step with the given order. A batch ends at <paramref name="maxRows"/> rows
        /// or once its JSON reaches <paramref name="maxBytes"/>. Reading stops with the step.
        /// </summary>
        public static async IAsyncEnumerable<IReadOnlyList<TRow>> ReadStepRowsAsync<TRow>(
            Stream utf8Json, int order, int maxRows, int maxBytes,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var cursor = new Cursor(utf8Json, hash: null);
            await cursor.ExpectAsync(JsonTokenType.StartObject, cancellationToken).ConfigureAwait(false);
            while (await cursor.ReadPropertyAsync(cancellationToken).ConfigureAwait(false) is { } property)
            {
                if (property != "steps")
                {
                    await cursor.SkipValueAsync(cancellationToken).ConfigureAwait(false);
                    continue;
                }

                await cursor.ExpectAsync(JsonTokenType.StartArray, cancellationToken).ConfigureAwait(false);
                while (await cursor.ReadAsync(cancellationToken).ConfigureAwait(false) == JsonTokenType.StartObject)
                {
                    int? stepOrder = null;
                    while (await cursor.ReadPropertyAsync(cancellationToken).ConfigureAwait(false) is { } stepProperty)
                    {
                        if (stepProperty == "order")
                        {
                            stepOrder = await cursor.ReadValueAsync<int>(cancellationToken).ConfigureAwait(false);
                        }
                        else if (stepProperty == "rows" && stepOrder == order)
                        {
                            await cursor.ExpectAsync(JsonTokenType.StartArray, cancellationToken).ConfigureAwait(false);
                            var batch = new List<TRow>();
                            var batchStart = cursor.Position;
                            while (await cursor.ReadItemAsync<TRow>(cancellationToken).ConfigureAwait(false) is { HasValue: true } item)
                            {
                                batch.Add(item.Value!);
                                if (batch.Count < maxRows && cursor.Position - batchStart < maxBytes) continue;
                                yield return batch;
                                batch = new List<TRow>();
                                batchStart = cursor.Position;
                            }
                            if (batch.Count > 0) yield return batch;
                            yield break;
                        }
                        else
                        {
                            await cursor.SkipValueAsync(cancellationToken).ConfigureAwait(false);
                        }
                    }
                }
            }
        }

        private static async Task<DeletionStep> ReadStepOutlineAsync(
            Cursor cursor, Dictionary<string, List<DeletionRowKeySample>> sampleKeys, CancellationToken cancellationToken)
        {
            var head = new JsonObject();
            var kept = new List<DeletionRowDump>();
            var sample = new List<DeletionRowKeySample>();
            var rowCount = 0;

            while (await cursor.ReadPropertyAsync(cancellationToken).ConfigureAwait(false) is { } property)
            {
                if (property != "rows")
                {
                    head[property] = await cursor.ReadValueAsync<JsonNode>(cancellationToken).ConfigureAwait(false);
                    continue;
                }

                // Which rows stay in memory, and which step a later pass finds, is decided here.
                if (!head.ContainsKey("order") || !head.ContainsKey("class"))
                {
                    throw new InvalidDataException("Deletion manifest step states its order and class after its rows.");
                }
                var keepRows = DeletionManifestOutline.KeepsRows(Convert<DeletionStep>(head).Class);

                await cursor.ExpectAsync(JsonTokenType.StartArray, cancellationToken).ConfigureAwait(false);
                if (keepRows)
                {
                    while (await cursor.ReadItemAsync<DeletionRowDump>(cancellationToken).ConfigureAwait(false) is { HasValue: true } item)
                    {
                        if (++rowCount > MaxRowsKept)
                        {
                            throw new InvalidDataException("Deletion manifest step for one exact key holds more rows than such a step can have.");
                        }
                        var row = item.Value ?? throw new InvalidDataException("Deletion manifest holds null where a row is expected.");
                        kept.Add(row);
                        AddSample(sample, row.Pk, row.Rk);
                    }
                }
                else
                {
                    while (await cursor.ReadItemAsync<DeletionRowKey>(cancellationToken).ConfigureAwait(false) is { HasValue: true } item)
                    {
                        rowCount++;
                        AddSample(sample, item.Value.Pk, item.Value.Rk);
                    }
                }
            }

            var step = Convert<DeletionStep>(head);
            step.Rows = kept;
            // The aggregate step counts its decrements; every other step counts its rows.
            var stated = step.Class == DeletionStepClass.Aggregate ? step.Decrements?.Count ?? 0 : rowCount;
            if (step.RowCount != stated)
            {
                throw new InvalidDataException(
                    $"Deletion manifest step Order={step.Order} Class={step.Class} Table={step.Table} states RowCount={step.RowCount} but holds {stated} entries.");
            }
            if (sample.Count > 0) sampleKeys[DeletionManifestOutline.SampleKeyOf(step)] = sample;
            return step;
        }

        private static void AddSample(List<DeletionRowKeySample> sample, string pk, string rk)
        {
            if (sample.Count < DeletionManifestOutline.SampleKeysPerTable)
            {
                sample.Add(new DeletionRowKeySample { Pk = pk, Rk = rk });
            }
        }

        private static T Convert<T>(JsonNode node)
        {
            try
            {
                return node.Deserialize<T>(DeletionManifestJson.SerializerOptions)
                    ?? throw new InvalidDataException("Deletion manifest holds null where an object is expected.");
            }
            catch (JsonException ex)
            {
                throw NotAManifest(ex);
            }
        }

        private static InvalidDataException NotAManifest(JsonException ex)
            => new InvalidDataException("Deletion manifest is not valid manifest JSON.", ex);

        /// <summary>One element of an array, or none at its end.</summary>
        private readonly record struct Item<T>(bool HasValue, T? Value);

        /// <summary>
        /// Forward-only position in the document. Holds one buffer that grows to the largest single
        /// value it has to hand out, which is one row.
        /// </summary>
        private sealed class Cursor
        {
            private const int InitialBufferBytes = 64 * 1024;

            // An Azure Tables entity is at most 1 MiB; escaping can multiply that by six.
            private const int MaxBufferBytes = 32 * 1024 * 1024;

            private readonly Stream _stream;
            private readonly IncrementalHash? _hash;
            private byte[] _buffer = new byte[InitialBufferBytes];
            private int _start;
            private int _end;
            private bool _endOfStream;
            private JsonReaderState _state;

            public Cursor(Stream stream, IncrementalHash? hash)
            {
                _stream = stream;
                _hash = hash;
            }

            public long BytesRead { get; private set; }

            /// <summary>Bytes consumed so far.</summary>
            public long Position => BytesRead - (_end - _start);

            private JsonTokenType Token { get; set; }
            private string? PropertyName { get; set; }

            public async ValueTask<JsonTokenType> ReadAsync(CancellationToken cancellationToken)
            {
                while (!TryRead()) await FillAsync(cancellationToken).ConfigureAwait(false);
                return Token;
            }

            public async ValueTask ExpectAsync(JsonTokenType expected, CancellationToken cancellationToken)
            {
                var actual = await ReadAsync(cancellationToken).ConfigureAwait(false);
                if (actual != expected) throw new InvalidDataException($"Deletion manifest holds {actual} where {expected} is expected.");
            }

            /// <summary>Name of the next property, or null at the end of the object.</summary>
            public async ValueTask<string?> ReadPropertyAsync(CancellationToken cancellationToken)
                => await ReadAsync(cancellationToken).ConfigureAwait(false) == JsonTokenType.PropertyName ? PropertyName : null;

            public async ValueTask<T?> ReadValueAsync<T>(CancellationToken cancellationToken)
                => (await ReadItemAsync<T>(cancellationToken).ConfigureAwait(false)).Value;

            public async ValueTask<Item<T>> ReadItemAsync<T>(CancellationToken cancellationToken)
            {
                Item<T> item;
                while (!TryReadItem(out item)) await FillAsync(cancellationToken).ConfigureAwait(false);
                return item;
            }

            /// <summary>Skips the next value token by token, so its size does not matter.</summary>
            public async ValueTask SkipValueAsync(CancellationToken cancellationToken)
            {
                var depth = 0;
                while (!TrySkip(ref depth)) await FillAsync(cancellationToken).ConfigureAwait(false);
            }

            /// <summary>Consumes what follows the document, which must be white space, so the hash covers the whole blob.</summary>
            public async ValueTask ReadToEndAsync(CancellationToken cancellationToken)
            {
                while (!TryRead())
                {
                    if (_endOfStream) return;
                    await FillAsync(cancellationToken).ConfigureAwait(false);
                }
                throw new InvalidDataException("Deletion manifest holds data after the document.");
            }

            private bool TryRead()
            {
                try
                {
                    var reader = OpenReader();
                    var read = reader.Read();
                    if (read)
                    {
                        Token = reader.TokenType;
                        PropertyName = Token == JsonTokenType.PropertyName ? reader.GetString() : null;
                    }
                    Commit(ref reader);
                    return read;
                }
                catch (JsonException ex)
                {
                    throw NotAManifest(ex);
                }
            }

            private bool TryReadItem<T>(out Item<T> item)
            {
                item = default;
                try
                {
                    var reader = OpenReader();
                    if (!reader.Read()) return false;
                    if (reader.TokenType != JsonTokenType.EndArray)
                    {
                        var probe = reader;
                        if (!probe.TrySkip()) return false;
                        item = new Item<T>(true, JsonSerializer.Deserialize<T>(ref reader, DeletionManifestJson.SerializerOptions));
                    }
                    Commit(ref reader);
                    return true;
                }
                catch (JsonException ex)
                {
                    throw NotAManifest(ex);
                }
            }

            private bool TrySkip(ref int depth)
            {
                try
                {
                    var reader = OpenReader();
                    while (reader.Read())
                    {
                        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray) depth++;
                        else if (reader.TokenType is JsonTokenType.EndObject or JsonTokenType.EndArray) depth--;
                        if (depth > 0) continue;
                        Commit(ref reader);
                        return true;
                    }
                    Commit(ref reader);
                    return false;
                }
                catch (JsonException ex)
                {
                    throw NotAManifest(ex);
                }
            }

            private Utf8JsonReader OpenReader()
                => new Utf8JsonReader(_buffer.AsSpan(_start, _end - _start), _endOfStream, _state);

            private void Commit(ref Utf8JsonReader reader)
            {
                _start += (int)reader.BytesConsumed;
                _state = reader.CurrentState;
            }

            /// <summary>Fills the free part of the buffer, and doubles it when one value already uses all of it.</summary>
            private async ValueTask FillAsync(CancellationToken cancellationToken)
            {
                if (_endOfStream) throw new InvalidDataException("Deletion manifest ends in the middle of the document.");

                var unread = _end - _start;
                if (unread == _buffer.Length && unread >= MaxBufferBytes)
                {
                    throw new InvalidDataException($"Deletion manifest holds a single value of more than {MaxBufferBytes} bytes.");
                }
                var target = unread == _buffer.Length ? new byte[_buffer.Length * 2] : _buffer;
                Buffer.BlockCopy(_buffer, _start, target, 0, unread);
                _buffer = target;
                _start = 0;
                _end = unread;

                var free = _buffer.AsMemory(_end);
                var read = await _stream.ReadAtLeastAsync(free, free.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
                _hash?.AppendData(_buffer, _end, read);
                _end += read;
                BytesRead += read;
                _endOfStream = read < free.Length;
            }
        }
    }

    /// <summary>The key of a manifest row; reading rows as keys leaves their columns unparsed.</summary>
    public readonly record struct DeletionRowKey(string Pk, string Rk);
}

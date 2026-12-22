/**
 * Stored JSON text as the value it holds. Audit and ops rows keep their details as JSON text, and a deletion's
 * totals as JSON text inside that: passed on as stored, every quote reaches the reader escaped once or twice.
 * Only an object or an array is read, text inside it included; any other string stays the text it is.
 */
export function parsedJsonText(value: unknown): unknown {
  if (typeof value === 'string') {
    const text = value.trim();
    if (!(text.startsWith('{') && text.endsWith('}')) && !(text.startsWith('[') && text.endsWith(']'))) return value;
    try {
      return parsedJsonText(JSON.parse(text));
    } catch {
      return value;
    }
  }
  if (Array.isArray(value)) return value.map(parsedJsonText);
  if (typeof value === 'object' && value !== null) {
    return Object.fromEntries(Object.entries(value).map(([key, inner]) => [key, parsedJsonText(inner)]));
  }
  return value;
}

/** The rows of a log page with their `details` read (see parsedJsonText); a page without a list has none. */
export function withParsedDetails<T extends { details?: string }>(rows: readonly T[] = []): Array<Omit<T, 'details'> & { details?: unknown }> {
  return rows.map((row) => (row.details === undefined ? row : { ...row, details: parsedJsonText(row.details) }));
}

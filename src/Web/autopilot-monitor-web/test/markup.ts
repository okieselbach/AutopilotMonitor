/**
 * The text a reader sees in server-rendered markup: tags out, the entities React escapes
 * decoded, whitespace collapsed, no space before punctuation.
 *
 * Every tag becomes a space, never "": removing tags outright can join the text around one
 * tag into a new tag, which code scanning reports as an incomplete sanitizer.
 * `&amp;` is decoded last so an escaped entity is not decoded twice.
 */
export function visibleText(html: string): string {
  return html
    .replace(/<[^>]+>/g, " ")
    .replace(/&#x27;/g, "'")
    .replace(/&quot;/g, '"')
    .replace(/&amp;/g, "&")
    .replace(/\s+/g, " ")
    .replace(/ ([.,;])/g, "$1")
    .trim();
}

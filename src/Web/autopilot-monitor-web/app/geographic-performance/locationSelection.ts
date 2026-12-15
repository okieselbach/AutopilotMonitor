/**
 * Hover keys and row anchors of the Geographic Performance page. One location key can appear
 * twice on the page: as a location of physical devices and as the Azure region of Cloud PCs
 * ("Frankfurt am Main, Hesse, DE"). The Cloud PC side gets a key of its own, so hovering one row
 * never highlights the other row or its marker, and a marker click scrolls to the right table.
 */
export function locationSelectionKey(locationKey: string, cloudPc: boolean): string {
  return cloudPc ? `cloudpc:${locationKey}` : locationKey;
}

/** DOM id of a table row; the map scrolls to it when the row's marker is clicked. */
export function locationRowId(selectionKey: string): string {
  return `loc-${selectionKey.replace(/[^a-zA-Z0-9]/g, "-")}`;
}

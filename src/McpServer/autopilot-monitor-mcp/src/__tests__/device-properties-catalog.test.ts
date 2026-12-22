/**
 * The device_properties catalog against what devices store. The fixture holds the property names and JSON types of 300
 * DeviceSnapshot rows from 11 tenants (names and types only). A key that no row carries matches nothing and looks
 * like "no such device"; refresh the fixture from the table when the agent starts to send a new property.
 */
import { describe, it, expect } from 'vitest';
import { readFileSync } from 'node:fs';
import { DEVICE_PROPERTIES_CATALOG } from '../resource-catalog.js';

const STORED = JSON.parse(readFileSync(new URL('./fixtures/device-snapshot-properties.json', import.meta.url), 'utf8')) as
  Record<string, Record<string, string>>;

describe('device_properties catalog', () => {
  it('lists only properties that devices store, with the type they are stored in', () => {
    const { _usage, ...groups } = DEVICE_PROPERTIES_CATALOG;
    expect(_usage).toBeDefined();
    const listed = Object.values(groups).flatMap((props) => Object.entries(props as Record<string, { type: string }>));
    expect(listed.length).toBeGreaterThan(20);
    const wrong = listed
      .map(([key, { type }]) => {
        const [eventType, property] = key.split('.');
        return `${key}: catalog ${type}, stored ${STORED[eventType]?.[property] ?? 'never'}`;
      })
      .filter((line) => !/catalog (\w+), stored \1$/.test(line));
    expect(wrong).toEqual([]);
  });
});

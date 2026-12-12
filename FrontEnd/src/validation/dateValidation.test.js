/* global process */
import test from 'node:test';
import assert from 'node:assert/strict';
import {
    BACKEND_MIN_YEAR,
    BACKEND_MAX_YEAR,
    parseStrictDateOnly,
    formatDateOnlyParts,
    compareDateOnly,
    getTodayDateOnly,
    isDateInYearRange,
    isDateBeforeToday,
    createDateOnlyValidator,
} from './dateValidation.js';

test('parseStrictDateOnly parses valid ISO dates including leap days and rejects impossible calendar dates', () => {
    assert.deepEqual(parseStrictDateOnly('2026-10-04'), { year: 2026, month: 10, day: 4 });
    assert.deepEqual(parseStrictDateOnly('2024-02-29'), { year: 2024, month: 2, day: 29 });
    assert.deepEqual(parseStrictDateOnly('2000-01-01'), { year: 2000, month: 1, day: 1 });
    assert.deepEqual(parseStrictDateOnly('2100-12-31'), { year: 2100, month: 12, day: 31 });

    assert.equal(parseStrictDateOnly('2025-02-29'), null);
    assert.equal(parseStrictDateOnly('2026-02-30'), null);
    assert.equal(parseStrictDateOnly('2026-13-01'), null);
    assert.equal(parseStrictDateOnly('2026-00-10'), null);
    assert.equal(parseStrictDateOnly('10/04/2026'), null);
    assert.equal(parseStrictDateOnly('not-a-date'), null);
    assert.equal(parseStrictDateOnly(''), null);
    assert.equal(parseStrictDateOnly(null), null);
});

test('compareDateOnly compares numeric year/month/day without UTC shifts across timezones', () => {
    const originalTz = process.env.TZ;
    try {
        for (const tz of ['Africa/Cairo', 'UTC', 'America/Los_Angeles']) {
            process.env.TZ = tz;
            const d1 = parseStrictDateOnly('2026-12-12');
            const d2 = parseStrictDateOnly('2026-12-12');
            const d3 = parseStrictDateOnly('2026-12-13');
            const dPrev = parseStrictDateOnly('2026-12-11');

            assert.equal(compareDateOnly(d1, d2), 0);
            assert.ok(compareDateOnly(d1, d3) < 0);
            assert.ok(compareDateOnly(d3, d1) > 0);
            assert.ok(compareDateOnly(dPrev, d1) < 0);
            assert.equal(formatDateOnlyParts(d1), '2026-12-12');
        }
    } finally {
        if (originalTz === undefined) {
            delete process.env.TZ;
        } else {
            process.env.TZ = originalTz;
        }
    }
});

test('getTodayDateOnly and isDateBeforeToday handle current day, yesterday, and midnight boundaries cleanly', () => {
    const startOfDay = new Date(2026, 11, 12, 0, 0, 0);
    const endOfDay = new Date(2026, 11, 12, 23, 59, 59);

    assert.deepEqual(getTodayDateOnly(startOfDay), { year: 2026, month: 12, day: 12 });
    assert.deepEqual(getTodayDateOnly(endOfDay), { year: 2026, month: 12, day: 12 });

    const today = parseStrictDateOnly('2026-12-12');
    const yesterday = parseStrictDateOnly('2026-12-11');
    const tomorrow = parseStrictDateOnly('2026-12-13');

    assert.equal(isDateBeforeToday(today, startOfDay), false);
    assert.equal(isDateBeforeToday(today, endOfDay), false);
    assert.equal(isDateBeforeToday(yesterday, startOfDay), true);
    assert.equal(isDateBeforeToday(yesterday, endOfDay), true);
    assert.equal(isDateBeforeToday(tomorrow, startOfDay), false);
});

test('isDateInYearRange matches backend 2000-2100 boundary range', () => {
    assert.equal(BACKEND_MIN_YEAR, 2000);
    assert.equal(BACKEND_MAX_YEAR, 2100);
    assert.equal(isDateInYearRange(parseStrictDateOnly('1999-12-31')), false);
    assert.equal(isDateInYearRange(parseStrictDateOnly('2000-01-01')), true);
    assert.equal(isDateInYearRange(parseStrictDateOnly('2100-12-31')), true);
    assert.equal(isDateInYearRange(parseStrictDateOnly('2101-01-01')), false);
});

test('createDateOnlyValidator supports reusable past-date and future-date rules for future forms', () => {
    const noPastValidator = createDateOnlyValidator({
        disallowPast: true,
        pastMessage: 'Date cannot be earlier than today.',
    });
    const noFutureValidator = createDateOnlyValidator({
        disallowFuture: true,
        futureMessage: 'Date cannot be in the future.',
    });
    const context = { now: new Date(2026, 11, 12, 0, 5, 0) };

    assert.equal(noPastValidator('2026-12-12', {}, context), null);
    assert.equal(noPastValidator('2026-12-13', {}, context), null);
    assert.equal(noPastValidator('2026-12-11', {}, context), 'Date cannot be earlier than today.');

    assert.equal(noFutureValidator('2026-12-12', {}, context), null);
    assert.equal(noFutureValidator('2026-12-11', {}, context), null);
    assert.equal(noFutureValidator('2026-12-13', {}, context), 'Date cannot be in the future.');
});

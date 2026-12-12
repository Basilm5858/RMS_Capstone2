import test from 'node:test';
import assert from 'node:assert/strict';
import {
    OVERLAP_ERROR_MESSAGE,
    isDateRangeLocallyValid,
} from './leaveRequestValidation.js';
import {
    createOverlapChecker,
} from './leaveOverlapCheck.js';

const wait = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

test('isDateRangeLocallyValid rejects empty, invalid, reversed, and out-of-range date pairs', () => {
    assert.equal(isDateRangeLocallyValid('', '2026-12-20'), false);
    assert.equal(isDateRangeLocallyValid('2026-12-20', ''), false);
    assert.equal(isDateRangeLocallyValid('2026-12-20', '2026-12-19'), false);
    assert.equal(isDateRangeLocallyValid('1999-12-31', '2026-12-20'), false);
    assert.equal(isDateRangeLocallyValid('2026-12-20', '2101-01-01'), false);
    assert.equal(isDateRangeLocallyValid('2026-02-30', '2026-03-01'), false);
    assert.equal(isDateRangeLocallyValid('2026-12-20', '2026-12-20'), true);
    assert.equal(isDateRangeLocallyValid('2026-12-20', '2026-12-25'), true);
});

test('invalid local date range does not call the availability API', async () => {
    let calls = 0;
    const states = [];
    const checker = createOverlapChecker({
        debounceMs: 10,
        checkOverlap: async () => {
            calls += 1;
            return { hasOverlap: false, message: null };
        },
        onStateChange: (state) => states.push(state),
    });

    checker.schedule({ startDate: '2026-12-20', endDate: '2026-12-19' });
    await wait(30);

    assert.equal(calls, 0);
    assert.equal(checker.getState().status, 'idle');
    checker.dispose();
});

test('debounces rapid date changes and aborts superseded in-flight requests', async () => {
    const calls = [];
    const signals = [];
    const deferred = [];

    const checker = createOverlapChecker({
        debounceMs: 25,
        checkOverlap: (payload, { signal }) => {
            calls.push(payload);
            signals.push(signal);
            return new Promise((resolve) => {
                deferred.push(resolve);
            });
        },
    });

    // Rapid updates within debounce window -> only the second schedule fires.
    checker.schedule({ startDate: '2026-12-10', endDate: '2026-12-12' });
    checker.schedule({ startDate: '2026-12-20', endDate: '2026-12-22' });
    await wait(45);

    assert.equal(calls.length, 1);
    assert.deepEqual(calls[0], {
        startDate: '2026-12-20',
        endDate: '2026-12-22',
        excludeTransactionId: null,
    });
    assert.equal(signals[0].aborted, false);

    // Change dates while first request is still in flight -> first request is aborted!
    checker.schedule({ startDate: '2026-12-25', endDate: '2026-12-26' });
    assert.equal(signals[0].aborted, true);

    await wait(45);
    assert.equal(calls.length, 2);

    // Resolve the newer request first as non-overlapping.
    deferred[1]({ hasOverlap: false, message: null });
    await wait(5);
    assert.equal(checker.getState().status, 'available');

    // Stale older response arrives late with hasOverlap=true -> MUST be ignored!
    deferred[0]({ hasOverlap: true, message: OVERLAP_ERROR_MESSAGE });
    await wait(5);
    assert.equal(checker.getState().status, 'available');
    assert.equal(checker.getState().message, null);

    checker.dispose();
});

test('endpoint failure clears stale results without falsely claiming availability or overlap', async () => {
    let failNext = false;
    const checker = createOverlapChecker({
        debounceMs: 5,
        checkOverlap: async () => {
            if (failNext) throw new Error('Network unavailable');
            return { hasOverlap: true, message: OVERLAP_ERROR_MESSAGE };
        },
    });

    checker.schedule({ startDate: '2026-12-20', endDate: '2026-12-22' });
    await wait(25);
    assert.equal(checker.getState().status, 'overlap');
    assert.equal(checker.getState().message, OVERLAP_ERROR_MESSAGE);

    failNext = true;
    checker.schedule({ startDate: '2026-12-23', endDate: '2026-12-24' });
    await wait(25);
    assert.equal(checker.getState().status, 'error');
    assert.notEqual(checker.getState().status, 'available');
    assert.equal(checker.getState().message, null);

    checker.dispose();
});

test('edit mode forwards excludeTransactionId to checkOverlap', async () => {
    const received = [];
    const checker = createOverlapChecker({
        debounceMs: 5,
        checkOverlap: async (payload) => {
            received.push(payload);
            return { hasOverlap: false, message: null };
        },
    });

    checker.schedule({
        startDate: '2026-12-20',
        endDate: '2026-12-22',
        excludeTransactionId: 77,
    });
    await wait(25);

    assert.deepEqual(received, [{
        startDate: '2026-12-20',
        endDate: '2026-12-22',
        excludeTransactionId: 77,
    }]);
    assert.equal(checker.getState().status, 'available');
    checker.dispose();
});

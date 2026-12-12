import {
    OVERLAP_ERROR_MESSAGE,
    getDateRangeKey,
    isDateRangeLocallyValid,
} from './leaveRequestValidation.js';

export const DEFAULT_OVERLAP_DEBOUNCE_MS = 300;

export const createInitialOverlapState = () => ({
    status: 'idle', // 'idle' | 'checking' | 'overlap' | 'available' | 'error'
    rangeKey: null,
    message: null,
});

/**
 * Reusable debounced async coordinator for leave date overlap checking.
 * - Does not invoke the API when the local date range is empty or invalid.
 * - Debounces rapid date changes (default 300ms).
 * - Aborts in-flight requests via AbortController and ignores stale responses
 *   using a monotonic sequence counter + range-key comparison.
 * - Never falsely marks a range available if the availability endpoint fails.
 */
export const createOverlapChecker = ({
    checkOverlap,
    debounceMs = DEFAULT_OVERLAP_DEBOUNCE_MS,
    onStateChange,
}) => {
    let timerId = null;
    let activeController = null;
    let latestSeq = 0;
    let currentState = createInitialOverlapState();

    const emit = (nextState) => {
        currentState = nextState;
        onStateChange?.(nextState);
    };

    const cancelPending = () => {
        if (timerId !== null) {
            clearTimeout(timerId);
            timerId = null;
        }
        if (activeController) {
            activeController.abort();
            activeController = null;
        }
    };

    const reset = () => {
        latestSeq += 1;
        cancelPending();
        emit(createInitialOverlapState());
    };

    const schedule = ({ startDate, endDate, excludeTransactionId = null }) => {
        latestSeq += 1;
        const requestSeq = latestSeq;
        cancelPending();

        if (!isDateRangeLocallyValid(startDate, endDate)) {
            emit(createInitialOverlapState());
            return;
        }

        const rangeKey = getDateRangeKey(startDate, endDate, excludeTransactionId);
        emit({
            status: 'checking',
            rangeKey,
            message: null,
        });

        const execute = async () => {
            timerId = null;
            if (requestSeq !== latestSeq) return;

            const controller = typeof AbortController !== 'undefined' ? new AbortController() : null;
            activeController = controller;

            try {
                const result = await checkOverlap(
                    { startDate, endDate, excludeTransactionId },
                    { signal: controller?.signal }
                );

                if (requestSeq !== latestSeq || controller?.signal?.aborted) {
                    return;
                }

                if (activeController === controller) {
                    activeController = null;
                }

                if (result?.hasOverlap) {
                    emit({
                        status: 'overlap',
                        rangeKey,
                        message: result.message || OVERLAP_ERROR_MESSAGE,
                    });
                } else if (result && result.hasOverlap === false) {
                    emit({
                        status: 'available',
                        rangeKey,
                        message: null,
                    });
                } else {
                    // Malformed or ambiguous payload: do not falsely claim available.
                    emit({
                        status: 'error',
                        rangeKey: null,
                        message: null,
                    });
                }
            } catch {
                if (requestSeq !== latestSeq || controller?.signal?.aborted) {
                    return;
                }

                if (activeController === controller) {
                    activeController = null;
                }

                // Endpoint failure: clear stale results without falsely claiming availability
                // or displaying an unconfirmed overlap error.
                emit({
                    status: 'error',
                    rangeKey: null,
                    message: null,
                });
            }
        };

        if (debounceMs <= 0) {
            void execute();
        } else {
            timerId = setTimeout(() => {
                void execute();
            }, debounceMs);
        }
    };

    const dispose = () => {
        latestSeq += 1;
        cancelPending();
    };

    const getState = () => currentState;

    return {
        schedule,
        reset,
        dispose,
        getState,
    };
};

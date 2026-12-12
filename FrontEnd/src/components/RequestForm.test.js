import test, { before, after, afterEach } from 'node:test';
import assert from 'node:assert/strict';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { Window } from 'happy-dom';
import { createServer } from 'vite';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const frontendRoot = path.resolve(__dirname, '../..');

let viteServer;
let domWindow;
let React;
let act;
let createRoot;
let FieldError;
let RequestForm;
let NotificationProvider;
let employeeService;
let requestService;
let originalGetSubstitutes;
let originalCheckOverlap;

const activeRoots = [];

const installDomGlobals = (win) => {
    globalThis.IS_REACT_ACT_ENVIRONMENT = true;
    globalThis.window = win;
    globalThis.document = win.document;
    globalThis.HTMLElement = win.HTMLElement;
    globalThis.Element = win.Element;
    globalThis.Node = win.Node;
    globalThis.Event = win.Event;
    globalThis.MouseEvent = win.MouseEvent;
    globalThis.FocusEvent = win.FocusEvent;
    globalThis.KeyboardEvent = win.KeyboardEvent;
    globalThis.InputEvent = win.InputEvent;
    globalThis.CustomEvent = win.CustomEvent;
    globalThis.DocumentFragment = win.DocumentFragment;
    globalThis.HTMLInputElement = win.HTMLInputElement;
    globalThis.HTMLTextAreaElement = win.HTMLTextAreaElement;
    globalThis.HTMLButtonElement = win.HTMLButtonElement;
    globalThis.getComputedStyle = win.getComputedStyle.bind(win);
    globalThis.requestAnimationFrame = (cb) => setTimeout(cb, 0);
    globalThis.cancelAnimationFrame = (id) => clearTimeout(id);
    Object.defineProperty(globalThis, 'navigator', {
        value: win.navigator,
        configurable: true,
    });
};

const renderElement = async (element) => {
    const container = domWindow.document.createElement('div');
    domWindow.document.body.appendChild(container);
    const root = createRoot(container);
    activeRoots.push({ root, container });
    await act(async () => {
        root.render(element);
    });
    return { container, root };
};

const clickElement = async (element) => {
    assert.ok(element, 'Expected clickable element to exist in DOM');
    await act(async () => {
        element.dispatchEvent(new domWindow.MouseEvent('mousedown', { bubbles: true, cancelable: true }));
        element.focus?.();
        element.dispatchEvent(new domWindow.MouseEvent('mouseup', { bubbles: true, cancelable: true }));
        element.dispatchEvent(new domWindow.MouseEvent('click', { bubbles: true, cancelable: true }));
    });
};

const setTextareaValue = async (textarea, value) => {
    const descriptor = Object.getOwnPropertyDescriptor(
        domWindow.HTMLTextAreaElement.prototype,
        'value'
    );
    await act(async () => {
        descriptor.set.call(textarea, value);
        textarea.dispatchEvent(new domWindow.Event('input', { bubbles: true }));
    });
};

const blurElement = async (element) => {
    await act(async () => {
        element.focus();
        element.blur();
    });
};

const selectCalendarDate = async (container, triggerSelector, isoDate) => {
    const trigger = container.querySelector(triggerSelector);
    await clickElement(trigger);

    const [targetYear, targetMonth] = isoDate.split('-').map(Number);
    const monthNames = [
        'January', 'February', 'March', 'April', 'May', 'June',
        'July', 'August', 'September', 'October', 'November', 'December',
    ];

    for (let step = 0; step < 36; step += 1) {
        const dayButton = container.querySelector(`button[aria-label="${isoDate}"]`);
        if (dayButton) {
            await clickElement(dayButton);
            return;
        }
        const heading = container.querySelector('.calendar-header .month-year')?.textContent || '';
        const [shownMonthName, shownYearRaw] = heading.trim().split(' ');
        const shownMonth = monthNames.indexOf(shownMonthName) + 1;
        const shownYear = Number(shownYearRaw);
        const diffMonths = (targetYear - shownYear) * 12 + (targetMonth - shownMonth);
        const navLabel = diffMonths > 0 ? 'Next month' : 'Previous month';
        const navButton = container.querySelector(`button[aria-label="${navLabel}"]`);
        assert.ok(navButton, `Expected calendar navigation button "${navLabel}" to exist`);
        await clickElement(navButton);
    }

    assert.fail(`Could not locate date button for ${isoDate}`);
};

before(async () => {
    domWindow = new Window({ url: 'http://localhost:5173/my-requests' });
    installDomGlobals(domWindow);

    // Import React and react-dom dynamically AFTER DOM globals exist so
    // ReactDOM's feature detection registers input/change listeners properly.
    const reactModule = await import('react');
    React = reactModule.default;
    act = reactModule.act;
    const reactDomClient = await import('react-dom/client');
    createRoot = reactDomClient.createRoot;

    viteServer = await createServer({
        root: frontendRoot,
        logLevel: 'silent',
        optimizeDeps: { noDiscovery: true },
        server: { middlewareMode: true, hmr: false, watch: null },
        appType: 'custom',
    });

    FieldError = (await viteServer.ssrLoadModule('/src/components/FieldError.jsx')).default;
    RequestForm = (await viteServer.ssrLoadModule('/src/components/RequestForm.jsx')).default;
    NotificationProvider = (await viteServer.ssrLoadModule('/src/context/NotificationContext.jsx')).NotificationProvider;
    employeeService = (await viteServer.ssrLoadModule('/src/services/employeeService.js')).default;
    requestService = (await viteServer.ssrLoadModule('/src/services/requestService.js')).default;

    originalGetSubstitutes = employeeService.getSubstitutes;
    originalCheckOverlap = requestService.checkOverlap;
    employeeService.getSubstitutes = async () => [
        { id: 102, name: 'Sara Hassan' },
    ];
    requestService.checkOverlap = async () => ({ hasOverlap: false, message: null });
});

afterEach(async () => {
    requestService.checkOverlap = async () => ({ hasOverlap: false, message: null });
    while (activeRoots.length > 0) {
        const { root, container } = activeRoots.pop();
        await act(async () => {
            root.unmount();
        });
        container.remove();
    }
});

after(async () => {
    if (employeeService && originalGetSubstitutes) {
        employeeService.getSubstitutes = originalGetSubstitutes;
    }
    if (requestService && originalCheckOverlap) {
        requestService.checkOverlap = originalCheckOverlap;
    }
    if (viteServer) {
        await viteServer.close();
    }
    if (domWindow) {
        await domWindow.happyDOM.close();
    }
});

const flushAsync = async (ms = 35) => {
    await act(async () => {
        await new Promise((resolve) => setTimeout(resolve, ms));
    });
};

const renderRequestForm = async (props = {}) => {
    const onSubmit = props.onSubmit || (async () => {});
    const onCancel = props.onCancel || (() => {});
    return renderElement(
        React.createElement(
            NotificationProvider,
            null,
            React.createElement(RequestForm, {
                mode: 'create',
                overlapDebounceMs: 10,
                onSubmit,
                onCancel,
                ...props,
            })
        )
    );
};

test('FieldError renders visible alert text with id and icon, and renders nothing when empty', async () => {
    const emptyRender = await renderElement(
        React.createElement(FieldError, { id: 'demo-error', error: null })
    );
    assert.equal(emptyRender.container.innerHTML, '');

    const activeRender = await renderElement(
        React.createElement(FieldError, {
            id: 'demo-error',
            error: 'End date must be on or after start date.',
        })
    );
    const errorNode = activeRender.container.querySelector('#demo-error');
    assert.ok(errorNode, 'FieldError node should be mounted');
    assert.equal(errorNode.getAttribute('role'), 'alert');
    assert.equal(errorNode.getAttribute('aria-live'), 'polite');
    assert.equal(errorNode.classList.contains('field-error'), true);
    assert.equal(errorNode.textContent, 'End date must be on or after start date.');
    assert.ok(errorNode.querySelector('svg'), 'FieldError should include a validation icon');
});

test('RequestForm opens with no inline errors or invalid borders', async () => {
    const { container } = await renderRequestForm();

    assert.equal(container.querySelectorAll('.field-error').length, 0);
    assert.equal(container.querySelectorAll('.invalid, .input-invalid').length, 0);
    assert.equal(container.querySelectorAll('[aria-invalid="true"]').length, 0);
});

test('Scenario A: selecting End Date earlier than Start Date renders inline error beneath End Date before Submit and clears on fix', async () => {
    const { container } = await renderRequestForm();

    await selectCalendarDate(container, '#request-start-date', '2026-12-20');
    assert.equal(container.querySelectorAll('.field-error').length, 0);

    await selectCalendarDate(container, '#request-end-date', '2026-12-19');

    const endTrigger = container.querySelector('#request-end-date');
    const endGroup = endTrigger.closest('.form-group');
    const endError = endGroup.querySelector('#request-end-date-error');

    assert.ok(endError, 'Error message must render directly inside the End Date form-group');
    assert.equal(endError.textContent, 'End date must be on or after start date.');
    assert.equal(endError.getAttribute('role'), 'alert');
    assert.equal(endTrigger.classList.contains('invalid'), true);
    assert.equal(endTrigger.getAttribute('aria-invalid'), 'true');
    assert.equal(endTrigger.getAttribute('aria-describedby'), 'request-end-date-error');
    assert.equal(container.querySelector('#request-start-date-error'), null, 'must not duplicate error under Start Date');

    // Correcting End Date removes error text and invalid styling immediately.
    await selectCalendarDate(container, '#request-end-date', '2026-12-20');
    assert.equal(container.querySelector('#request-end-date-error'), null);
    assert.equal(endTrigger.classList.contains('invalid'), false);
    assert.equal(endTrigger.getAttribute('aria-invalid'), null);
});

test('Scenario B: Reason textarea shows inline error on blur, clears on valid text, and reappears on whitespace-only input', async () => {
    const { container } = await renderRequestForm();
    const textarea = container.querySelector('#leaveRationale');
    const group = textarea.closest('.form-group');

    await blurElement(textarea);
    const errorAfterBlur = group.querySelector('#leaveRationale-error');
    assert.ok(errorAfterBlur, 'Reason error must render directly below textarea on blur');
    assert.equal(errorAfterBlur.textContent, 'A reason of at most 500 characters is required.');
    assert.equal(textarea.classList.contains('input-invalid'), true);
    assert.equal(textarea.getAttribute('aria-invalid'), 'true');

    await setTextareaValue(textarea, 'Family trip');
    assert.equal(group.querySelector('#leaveRationale-error'), null);
    assert.equal(textarea.classList.contains('input-invalid'), false);

    await setTextareaValue(textarea, '   ');
    const errorAfterWhitespace = group.querySelector('#leaveRationale-error');
    assert.ok(errorAfterWhitespace, 'Whitespace-only reason must trigger inline error immediately');
    assert.equal(errorAfterWhitespace.textContent, 'A reason of at most 500 characters is required.');
});

test('Scenario C: required date pickers and Sick Leave dropzone display inline errors on blur before Submit', async () => {
    const { container } = await renderRequestForm();

    const startTrigger = container.querySelector('#request-start-date');
    const endTrigger = container.querySelector('#request-end-date');

    await blurElement(startTrigger);
    assert.equal(
        startTrigger.closest('.form-group').querySelector('#request-start-date-error')?.textContent,
        'Start date is required.'
    );

    await blurElement(endTrigger);
    assert.equal(
        endTrigger.closest('.form-group').querySelector('#request-end-date-error')?.textContent,
        'End date is required.'
    );

    // Switch Leave Type to Sick Leave and blur empty upload dropzone.
    await clickElement(container.querySelector('#request-leave-type'));
    const sickOption = [...container.querySelectorAll('.custom-select-option')]
        .find((btn) => btn.textContent?.includes('Sick Leave'));
    await clickElement(sickOption);

    const dropzone = container.querySelector('.upload-dropzone');
    assert.ok(dropzone, 'Sick Leave upload dropzone should appear');
    await blurElement(dropzone);

    const docsError = container.querySelector('#request-medical-documents-error');
    assert.ok(docsError, 'Medical documents inline error must render beneath upload dropzone on blur');
    assert.equal(docsError.textContent, 'Sick leave requires a medical document.');
    assert.equal(dropzone.classList.contains('upload-dropzone-invalid'), true);
});

test('Scenario D: submitting an invalid form blocks API calls and renders all inline field errors without a duplicate global banner', async () => {
    let submitCalls = 0;
    const { container } = await renderRequestForm({
        onSubmit: async () => {
            submitCalls += 1;
        },
    });

    const submitButton = container.querySelector('button[type="submit"]');
    await clickElement(submitButton);

    assert.equal(submitCalls, 0);
    assert.equal(container.querySelector('#request-start-date-error')?.textContent, 'Start date is required.');
    assert.equal(container.querySelector('#request-end-date-error')?.textContent, 'End date is required.');
    assert.equal(
        container.querySelector('#leaveRationale-error')?.textContent,
        'A reason of at most 500 characters is required.'
    );
    assert.equal(container.querySelector('.form-error-banner'), null);
});

test('Scenario E: field-specific backend validation error renders beneath the mapped control and clears on edit', async () => {
    let submitCalls = 0;
    const { container } = await renderRequestForm({
        onSubmit: async () => {
            submitCalls += 1;
            throw {
                response: {
                    status: 400,
                    data: {
                        errors: {
                            StartDate: ['Start date is outside the supported range.'],
                        },
                    },
                },
            };
        },
    });

    await selectCalendarDate(container, '#request-start-date', '2026-12-20');
    await selectCalendarDate(container, '#request-end-date', '2026-12-21');
    await setTextareaValue(container.querySelector('#leaveRationale'), 'Planned annual leave');

    await clickElement(container.querySelector('button[type="submit"]'));

    assert.equal(submitCalls, 1);
    const startError = container.querySelector('#request-start-date-error');
    assert.ok(startError, 'Mapped backend error must appear beneath Start Date');
    assert.equal(startError.textContent, 'Start date is outside the supported range.');
    assert.equal(container.querySelector('.form-error-banner'), null);

    // Editing Start Date clears the stale server error immediately.
    await selectCalendarDate(container, '#request-start-date', '2026-12-20');
    assert.equal(container.querySelector('#request-start-date-error'), null);
});

test('Overlap: selecting overlapping Start/End dates displays error beneath End Date before Submit, blocks Create, and clears on non-overlapping range while preserving unrelated errors', async () => {
    const overlapCalls = [];
    let submitCalls = 0;

    requestService.checkOverlap = async (payload) => {
        overlapCalls.push(payload);
        const overlaps = payload.startDate <= '2026-12-22' && payload.endDate >= '2026-12-20';
        return {
            hasOverlap: overlaps,
            message: overlaps ? 'Request overlaps an existing active request' : null,
        };
    };

    const { container } = await renderRequestForm({
        onSubmit: async () => {
            submitCalls += 1;
        },
    });

    // Trigger an unrelated Reason blur error first to verify it is preserved.
    await blurElement(container.querySelector('#leaveRationale'));
    assert.equal(
        container.querySelector('#leaveRationale-error')?.textContent,
        'A reason of at most 500 characters is required.'
    );

    // Invalid local range (End < Start) must NOT call availability API.
    await selectCalendarDate(container, '#request-start-date', '2026-12-21');
    await selectCalendarDate(container, '#request-end-date', '2026-12-19');
    await flushAsync(35);
    assert.equal(overlapCalls.length, 0);
    assert.equal(
        container.querySelector('#request-end-date-error')?.textContent,
        'End date must be on or after start date.'
    );

    // Selecting End Date = 2026-12-22 triggers automatic check -> shows overlap error under End Date before Submit!
    await selectCalendarDate(container, '#request-end-date', '2026-12-22');
    await flushAsync(40);

    assert.equal(overlapCalls.length, 1);
    assert.deepEqual(overlapCalls[0], {
        startDate: '2026-12-21',
        endDate: '2026-12-22',
        excludeTransactionId: null,
    });

    const endTrigger = container.querySelector('#request-end-date');
    const endError = endTrigger.closest('.form-group').querySelector('#request-end-date-error');
    assert.ok(endError, 'Overlap error must render directly below End Date');
    assert.equal(endError.textContent, 'Request overlaps an existing active request');
    assert.equal(endTrigger.classList.contains('invalid'), true);
    assert.equal(endTrigger.getAttribute('aria-invalid'), 'true');
    assert.equal(endTrigger.getAttribute('aria-describedby'), 'request-end-date-error');
    assert.equal(container.querySelector('.form-error-banner'), null, 'must not render overlap in global banner');

    // Fill a valid reason and click Submit while overlap is confirmed -> Create API must NOT be called.
    await setTextareaValue(container.querySelector('#leaveRationale'), 'Winter break');
    await clickElement(container.querySelector('button[type="submit"]'));
    assert.equal(submitCalls, 0);
    assert.equal(
        container.querySelector('#request-end-date-error')?.textContent,
        'Request overlaps an existing active request'
    );

    // Trigger unrelated Reason error again, then change Start/End Date to a non-overlapping range.
    await setTextareaValue(container.querySelector('#leaveRationale'), '');
    await selectCalendarDate(container, '#request-start-date', '2026-12-26');
    await selectCalendarDate(container, '#request-end-date', '2026-12-27');
    await flushAsync(40);

    assert.equal(container.querySelector('#request-end-date-error'), null, 'overlap error must clear automatically');
    assert.equal(endTrigger.classList.contains('invalid'), false);
    assert.equal(
        container.querySelector('#leaveRationale-error')?.textContent,
        'A reason of at most 500 characters is required.',
        'unrelated field errors must be preserved when overlap clears'
    );
});

test('Overlap: Edit mode passes excludeTransactionId and server-side overlap errors map directly beneath End Date', async () => {
    const overlapCalls = [];
    requestService.checkOverlap = async (payload) => {
        overlapCalls.push(payload);
        return { hasOverlap: false, message: null };
    };

    const { container } = await renderRequestForm({
        mode: 'edit',
        request: {
            id: 42,
            transactionTypesID: 2,
            startDate: '2026-12-20T00:00:00',
            endDate: '2026-12-21T00:00:00',
            leaveRationale: 'Existing pending leave',
        },
        onSubmit: async () => {
            throw {
                response: {
                    status: 400,
                    data: { message: 'Request overlaps an existing active request' },
                },
            };
        },
    });

    // Changing Start Date in edit mode triggers overlap check excluding transaction 42.
    await selectCalendarDate(container, '#request-start-date', '2026-12-19');
    await flushAsync(40);

    assert.equal(overlapCalls.length, 1);
    assert.deepEqual(overlapCalls[0], {
        startDate: '2026-12-19',
        endDate: '2026-12-21',
        excludeTransactionId: 42,
    });
    assert.equal(container.querySelector('#request-end-date-error'), null);

    // If a race occurs and server rejects on Submit with overlap, it maps directly beneath End Date (not form banner).
    await clickElement(container.querySelector('button[type="submit"]'));
    assert.equal(
        container.querySelector('#request-end-date-error')?.textContent,
        'Request overlaps an existing active request'
    );
    assert.equal(container.querySelector('.form-error-banner'), null);
});

test('Overlap: endpoint failure does not show a false overlap error and allows authoritative Submit', async () => {
    let submitCalls = 0;
    requestService.checkOverlap = async () => {
        throw new Error('Temporary network outage');
    };

    const { container } = await renderRequestForm({
        onSubmit: async () => {
            submitCalls += 1;
        },
    });

    await selectCalendarDate(container, '#request-start-date', '2026-12-20');
    await selectCalendarDate(container, '#request-end-date', '2026-12-21');
    await setTextareaValue(container.querySelector('#leaveRationale'), 'Planned trip');
    await flushAsync(40);

    assert.equal(container.querySelector('#request-end-date-error'), null);
    await clickElement(container.querySelector('button[type="submit"]'));
    assert.equal(submitCalls, 1);
});

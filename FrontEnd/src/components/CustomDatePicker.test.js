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
let CustomDatePicker;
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
    globalThis.HTMLSelectElement = win.HTMLSelectElement;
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

const changeSelectValue = async (selectElement, nextValue) => {
    assert.ok(selectElement, 'Expected select element to exist in DOM');
    const descriptor = Object.getOwnPropertyDescriptor(
        domWindow.HTMLSelectElement.prototype,
        'value'
    );
    await act(async () => {
        descriptor.set.call(selectElement, String(nextValue));
        selectElement.dispatchEvent(new domWindow.Event('change', { bubbles: true }));
    });
};

const pressKey = async (element, key) => {
    await act(async () => {
        element.dispatchEvent(new domWindow.KeyboardEvent('keydown', { key, bubbles: true, cancelable: true }));
    });
};

before(async () => {
    domWindow = new Window({ url: 'http://localhost:5173/employees' });
    installDomGlobals(domWindow);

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

    CustomDatePicker = (await viteServer.ssrLoadModule('/src/components/CustomDatePicker.jsx')).default;
    FieldError = (await viteServer.ssrLoadModule('/src/components/FieldError.jsx')).default;
    RequestForm = (await viteServer.ssrLoadModule('/src/components/RequestForm.jsx')).default;
    NotificationProvider = (await viteServer.ssrLoadModule('/src/context/NotificationContext.jsx')).NotificationProvider;
    employeeService = (await viteServer.ssrLoadModule('/src/services/employeeService.js')).default;
    requestService = (await viteServer.ssrLoadModule('/src/services/requestService.js')).default;

    originalGetSubstitutes = employeeService.getSubstitutes;
    originalCheckOverlap = requestService.checkOverlap;
    employeeService.getSubstitutes = async () => [];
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

const renderControlledPicker = async ({ initialValue = '', ...pickerProps } = {}) => {
    const changes = [];
    const blurs = [];

    function Harness() {
        const [val, setVal] = React.useState(initialValue);
        return React.createElement(
            'div',
            null,
            React.createElement(CustomDatePicker, {
                id: 'test-datepicker',
                label: 'Date of Employment *',
                value: val,
                onChange: (next) => {
                    changes.push(next);
                    setVal(next);
                },
                onBlur: () => {
                    blurs.push(val);
                },
                ...pickerProps,
            }),
            React.createElement('span', { id: 'current-value' }, val)
        );
    }

    const rendered = await renderElement(React.createElement(Harness));
    return { ...rendered, changes, blurs };
};

test('1 & 2. month and year selectors render with all 12 months and broad historical/future year range', async () => {
    const { container } = await renderControlledPicker({ initialValue: '2026-06-15' });

    await clickElement(container.querySelector('#test-datepicker'));

    const monthSelect = container.querySelector('select[aria-label="Select month"]');
    const yearSelect = container.querySelector('select[aria-label="Select year"]');
    assert.ok(monthSelect, 'Month selector must render');
    assert.ok(yearSelect, 'Year selector must render');

    const months = [...monthSelect.options].map((opt) => opt.textContent);
    assert.deepEqual(months, [
        'January', 'February', 'March', 'April', 'May', 'June',
        'July', 'August', 'September', 'October', 'November', 'December',
    ]);
    assert.equal(monthSelect.value, '5'); // June (0-indexed)

    const years = [...yearSelect.options].map((opt) => Number(opt.value));
    assert.ok(years.includes(1950), 'Should include historical year 1950');
    assert.ok(years.includes(2016), 'Should include historical year 2016');
    assert.ok(years.includes(2026), 'Should include current year 2026');
    assert.ok(years.includes(2100), 'Should include upper leave year 2100');
    assert.equal(yearSelect.value, '2026');
});

test('3, 4, 5, 6 & 7. selecting month and year jumps directly to December 2016 without mutating value until day click', async () => {
    const { container, changes } = await renderControlledPicker({ initialValue: '2026-05-10' });

    await clickElement(container.querySelector('#test-datepicker'));

    const monthSelect = container.querySelector('select[aria-label="Select month"]');
    const yearSelect = container.querySelector('select[aria-label="Select year"]');

    // Jump to April (30 days) first
    await changeSelectValue(monthSelect, 3);
    assert.equal(container.querySelectorAll('.calendar-day:not(.empty)').length, 30);
    assert.equal(changes.length, 0, 'Changing month must not modify selected value');
    assert.equal(container.querySelector('#current-value').textContent, '2026-05-10');

    // Jump directly to December 2016 (31 days) without using monthly arrows
    await changeSelectValue(monthSelect, 11);
    await changeSelectValue(yearSelect, 2016);

    assert.equal(monthSelect.value, '11');
    assert.equal(yearSelect.value, '2016');
    assert.equal(container.querySelector('.calendar-header .month-year')?.textContent, 'December 2016');
    assert.equal(container.querySelectorAll('.calendar-day:not(.empty)').length, 31);
    assert.equal(changes.length, 0, 'Changing month and year must not trigger onChange');
    assert.equal(container.querySelector('#current-value').textContent, '2026-05-10');

    // Verify previously selected date remains highlighted if navigating back to May 2026
    await changeSelectValue(yearSelect, 2026);
    await changeSelectValue(monthSelect, 4);
    const previouslySelected = container.querySelector('button[aria-label="2026-05-10"]');
    assert.equal(previouslySelected?.getAttribute('aria-pressed'), 'true');
    assert.equal(previouslySelected?.classList.contains('selected'), true);

    // Jump directly back to December 2016 and click Dec 15, 2016
    await changeSelectValue(monthSelect, 11);
    await changeSelectValue(yearSelect, 2016);
    await clickElement(container.querySelector('button[aria-label="2016-12-15"]'));

    assert.deepEqual(changes, ['2016-12-15']);
    assert.equal(container.querySelector('#current-value').textContent, '2016-12-15');
    assert.equal(container.querySelector('.calendar-popup'), null, 'Popup should close after day selection');
});

test('8 & 9. previous/next arrow buttons navigate months and handle December/January year transitions', async () => {
    const { container, changes } = await renderControlledPicker({ initialValue: '2026-12-10' });

    await clickElement(container.querySelector('#test-datepicker'));

    const monthSelect = container.querySelector('select[aria-label="Select month"]');
    const yearSelect = container.querySelector('select[aria-label="Select year"]');
    const nextButton = container.querySelector('button[aria-label="Next month"]');
    const prevButton = container.querySelector('button[aria-label="Previous month"]');

    // December 2026 -> January 2027
    await clickElement(nextButton);
    assert.equal(monthSelect.value, '0');
    assert.equal(yearSelect.value, '2027');
    assert.equal(container.querySelector('.calendar-header .month-year')?.textContent, 'January 2027');
    assert.ok(container.querySelector('button[aria-label="2027-01-31"]'));

    // January 2027 -> December 2026
    await clickElement(prevButton);
    assert.equal(monthSelect.value, '11');
    assert.equal(yearSelect.value, '2026');
    assert.equal(container.querySelector('.calendar-header .month-year')?.textContent, 'December 2026');

    // December 2026 -> November 2026 (30 days)
    await clickElement(prevButton);
    assert.equal(monthSelect.value, '10');
    assert.equal(yearSelect.value, '2026');
    assert.equal(container.querySelectorAll('.calendar-day:not(.empty)').length, 30);
    assert.equal(changes.length, 0, 'Arrow navigation must not change selected value');
});

test('10. leap-year February (2024, 2000) vs non-leap February (2025, 2100) and Jan 31 -> Feb transition', async () => {
    const { container } = await renderControlledPicker({ initialValue: '2024-02-29' });

    await clickElement(container.querySelector('#test-datepicker'));

    const monthSelect = container.querySelector('select[aria-label="Select month"]');
    const yearSelect = container.querySelector('select[aria-label="Select year"]');

    // Leap year 2024: 29 days, 2024-02-29 selected
    assert.equal(container.querySelectorAll('.calendar-day:not(.empty)').length, 29);
    assert.ok(container.querySelector('button[aria-label="2024-02-29"]'));

    // Switch year to non-leap 2025 while value is 2024-02-29 -> stays on February (28 days, no overflow to March)
    await changeSelectValue(yearSelect, 2025);
    assert.equal(monthSelect.value, '1');
    assert.equal(yearSelect.value, '2025');
    assert.equal(container.querySelectorAll('.calendar-day:not(.empty)').length, 28);
    assert.equal(container.querySelector('button[aria-label="2025-02-29"]'), null);

    // Century leap year 2000 -> 29 days
    await changeSelectValue(yearSelect, 2000);
    assert.equal(container.querySelectorAll('.calendar-day:not(.empty)').length, 29);
    assert.ok(container.querySelector('button[aria-label="2000-02-29"]'));

    // Century non-leap year 2100 -> 28 days
    await changeSelectValue(yearSelect, 2100);
    assert.equal(container.querySelectorAll('.calendar-day:not(.empty)').length, 28);
    assert.equal(container.querySelector('button[aria-label="2100-02-29"]'), null);
});

test('11. historical years remain selectable and already-selected years outside custom bounds stay available', async () => {
    const { container, changes } = await renderControlledPicker({
        initialValue: '1945-07-04',
        minYear: 2000,
        maxYear: 2030,
    });

    await clickElement(container.querySelector('#test-datepicker'));

    const yearSelect = container.querySelector('select[aria-label="Select year"]');
    const years = [...yearSelect.options].map((opt) => Number(opt.value));
    assert.equal(yearSelect.value, '1945');
    assert.ok(years.includes(1945), 'Selected year outside custom minYear must still be included');
    assert.ok(years.includes(2016));

    await changeSelectValue(yearSelect, 2005);
    await clickElement(container.querySelector('button[aria-label="2005-07-01"]'));
    assert.deepEqual(changes, ['2005-07-01']);
});

test('12, 13 & 15. backward-compatible props, Early Validation FieldError visibility, accessibility attributes, and Escape key', async () => {
    const blurs = [];
    const { container } = await renderElement(
        React.createElement(
            'div',
            { className: 'form-group' },
            React.createElement(CustomDatePicker, {
                id: 'compat-date',
                label: 'End Date *',
                placeholder: 'Pick end date',
                value: '',
                onChange: () => {},
                onBlur: () => blurs.push('blurred'),
                error: 'End date must be on or after start date.',
                ariaDescribedBy: 'compat-date-error',
            }),
            React.createElement(FieldError, {
                id: 'compat-date-error',
                error: 'End date must be on or after start date.',
            })
        )
    );

    const trigger = container.querySelector('#compat-date');
    assert.equal(trigger.getAttribute('aria-invalid'), 'true');
    assert.equal(trigger.getAttribute('aria-describedby'), 'compat-date-error');
    assert.equal(trigger.getAttribute('aria-haspopup'), 'dialog');
    assert.equal(trigger.getAttribute('aria-expanded'), 'false');
    assert.equal(trigger.classList.contains('invalid'), true);

    const errorNode = container.querySelector('#compat-date-error');
    assert.equal(errorNode?.textContent, 'End date must be on or after start date.');

    // Open calendar dialog -> aria-expanded="true" and dialog role present
    await clickElement(trigger);
    assert.equal(trigger.getAttribute('aria-expanded'), 'true');
    const dialog = container.querySelector('.calendar-popup[role="dialog"]');
    assert.ok(dialog, 'Calendar popup must expose role="dialog"');
    assert.equal(dialog.getAttribute('aria-label'), 'End Date * calendar');

    // Escape closes popup cleanly and invokes onBlur
    await pressKey(dialog, 'Escape');
    assert.equal(container.querySelector('.calendar-popup'), null);
    assert.equal(trigger.getAttribute('aria-expanded'), 'false');
    assert.ok(blurs.length >= 1, 'Escape on open calendar should notify onBlur');
});

test('14. disabled state prevents opening calendar, navigation, and selection', async () => {
    const { container, changes } = await renderControlledPicker({
        initialValue: '2026-12-10',
        disabled: true,
    });

    const trigger = container.querySelector('#test-datepicker');
    assert.equal(trigger.disabled, true);
    assert.equal(trigger.classList.contains('disabled'), true);

    await clickElement(trigger);
    assert.equal(container.querySelector('.calendar-popup'), null, 'Disabled picker must not open popup');
    assert.equal(changes.length, 0);
});

test('RequestForm integration: month/year navigation alone does not trigger overlap check, while day selection preserves Early Validation & overlap', async () => {
    const overlapCalls = [];
    requestService.checkOverlap = async (payload) => {
        overlapCalls.push(payload);
        return { hasOverlap: true, message: 'Request overlaps an existing active request' };
    };

    const { container } = await renderElement(
        React.createElement(
            NotificationProvider,
            null,
            React.createElement(RequestForm, {
                mode: 'create',
                overlapDebounceMs: 10,
                onSubmit: async () => {},
                onCancel: () => {},
            })
        )
    );

    // Open Start Date and navigate month/year without clicking a day
    await clickElement(container.querySelector('#request-start-date'));
    await changeSelectValue(container.querySelector('select[aria-label="Select month"]'), 11);
    await changeSelectValue(container.querySelector('select[aria-label="Select year"]'), 2026);
    await act(async () => { await new Promise((r) => setTimeout(r, 30)); });

    assert.equal(overlapCalls.length, 0, 'Navigating month/year must not trigger overlap API');
    assert.equal(container.querySelector('#request-start-date-error'), null);

    // Select Start Date = 2026-12-20
    await clickElement(container.querySelector('button[aria-label="2026-12-20"]'));

    // Open End Date, navigate month/year without clicking a day -> still no overlap call
    await clickElement(container.querySelector('#request-end-date'));
    await changeSelectValue(container.querySelector('select[aria-label="Select year"]'), 2026);
    await changeSelectValue(container.querySelector('select[aria-label="Select month"]'), 11);
    await act(async () => { await new Promise((r) => setTimeout(r, 30)); });
    assert.equal(overlapCalls.length, 0, 'Navigating End Date month/year alone must not trigger overlap API');

    // Select End Date = 2026-12-19 (before Start Date) -> local Early Validation triggers, still 0 overlap calls
    await clickElement(container.querySelector('button[aria-label="2026-12-19"]'));
    await act(async () => { await new Promise((r) => setTimeout(r, 30)); });
    assert.equal(overlapCalls.length, 0);
    assert.equal(
        container.querySelector('#request-end-date-error')?.textContent,
        'End date must be on or after start date.'
    );

    // Now select valid End Date = 2026-12-22 -> overlap API fires and displays overlap error
    await clickElement(container.querySelector('#request-end-date'));
    await clickElement(container.querySelector('button[aria-label="2026-12-22"]'));
    await act(async () => { await new Promise((r) => setTimeout(r, 40)); });
    assert.equal(overlapCalls.length, 1);
    assert.equal(
        container.querySelector('#request-end-date-error')?.textContent,
        'Request overlaps an existing active request'
    );
});

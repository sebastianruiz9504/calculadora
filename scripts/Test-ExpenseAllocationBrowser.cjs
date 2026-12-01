'use strict';
// Headless preview only. All module API responses are isolated fixtures.
const fs = require('node:fs'), path = require('node:path'), assert = require('node:assert/strict');
const { chromium } = require(process.env.PLAYWRIGHT_MODULE || 'C:/cwt/files-browser-runtime/node_modules/playwright');
const root = process.env.EXPENSE_ARTIFACT_ROOT || 'C:/cwt/artifacts/expense-allocation-20261130';
fs.mkdirSync(path.join(root, 'preview'), { recursive: true });
const units = ['Cloud', 'Copiers', 'Boris', 'Servicios Profesionales', 'Hardware'];
const areas = ['Ventas', 'Tecnología', 'Comercial', 'Administración y Finanzas', 'Soporte', 'Marketing', 'Business Development'];
const catalog = { centers: units.flatMap((unit, i) => areas.map((area, j) => ({ id: `fixture-${i}-${j}`, code: `10${i + 1}-0${j}`, name: `${unit} · ${area}`, unit, area }))), categories: { 645250006: 'Gastos de oficina', 645250010: 'Licenciamiento' }, rules: [] };
const rows = Array.from({ length: 5 }, (_, i) => ({ id: `00000000-0000-4000-8000-00000000000${i + 1}`, eTag: 'W/"1"', number: `PRUEBA-${i + 1}`, provider: ['Proveedor licencias', 'Servicios compartidos', 'Gasto de oficina', 'Transporte equipos', 'Equipo comercial'][i], nit: '900000001', description: i === 1 ? 'Gasto compartido entre los cinco centros' : 'Concepto de prueba local', date: '2025-12-15T05:00:00Z', base: 1000000.01, total: 1190000.01, vat: 190000, hasBase: true, categoryName: 'Gastos de oficina', category: 645250006, status: i === 0 ? 'automatic' : 'pending', reason: i === 0 ? 'Regla por proveedor y categoría' : 'Sin regla de distribución. Define los porcentajes.', revision: 0, saved: null, shares: i === 0 ? [{ code: '101-01', percent: 100, amount: 1000000.01 }] : [] }));
const calls = [], saves = [], history = new Map(), errors = []; let rejectSave = false;
const pageData = q => ({ items: q.get('page') === '2' ? rows.slice(3) : rows, page: Number(q.get('page') || 1), total: 27, hasMore: q.get('page') !== '2', cookie: '<cookie page="1"/>', refreshedAt: new Date().toISOString() });
(async () => {
    const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH || 'C:/Program Files/Google/Chrome/Application/chrome.exe', headless: true });
    const context = await browser.newContext({ viewport: { width: 1500, height: 1100 }, locale: 'es-CO' });
    const page = await context.newPage(); page.setDefaultTimeout(10000); page.on('pageerror', e => errors.push(e.message)); page.on('dialog', d => d.accept());
    await page.route('**/ExpenseAllocation/**', async route => {
        const request = route.request(), url = new URL(request.url()), action = url.pathname.split('/').pop(); calls.push({ action, method: request.method(), query: Object.fromEntries(url.searchParams) });
        let result;
        if (action === 'Bootstrap') result = { catalog, page: pageData(url.searchParams) };
        else if (action === 'Page') result = pageData(url.searchParams);
        else if (action === 'Catalog') result = catalog;
        else if (action === 'History') result = history.get(url.searchParams.get('id')) || [];
        else if (action === 'Save') {
            if (rejectSave) return route.fulfill({ status: 400, json: { message: 'El gasto cambió desde que lo abriste. Actualiza para revisar sus valores.' } });
            assert(request.headers()['requestverificationtoken'], 'Missing antiforgery header');
            const commands = request.postDataJSON(); saves.push(commands);
            result = { items: commands.map(c => { const row = rows.find(r => r.id === c.id); row.revision++; row.status = c.confirm ? 'confirmed' : 'draft'; row.eTag = `W/"${row.revision + 1}"`; row.shares = c.shares.map(s => ({ ...s, amount: row.base * s.percent / 100 })); row.saved = { base: row.base, revision: row.revision, status: row.status, author: 'Revisor de prueba', reviewedAt: new Date().toISOString(), note: c.note, ruleId: '', shares: row.shares }; history.set(row.id, [{ snapshot: row.saved }, ...(history.get(row.id) || [])]); return row; }) };
        } else if (action === 'Rule') { const rule = request.postDataJSON(); catalog.rules.push({ ...rule, id: 'fixture-rule', eTag: 'W/"1"' }); result = catalog; }
        else throw new Error('Unexpected endpoint ' + action);
        await route.fulfill({ json: result });
    });
    try {
        await page.goto(process.env.EXPENSE_PREVIEW_URL || 'http://127.0.0.1:5271/Preview', { waitUntil: 'networkidle' });
        assert.equal(await page.locator('#eaRows tr').count(), 5);
        assert.equal(calls.filter(c => c.action === 'Bootstrap').length, 1);
        await page.screenshot({ path: path.join(root, 'preview/weekly-desktop.png'), fullPage: true });
        await page.locator('[data-mode="period"]').click();
        await page.locator('#eaMonth').fill('2025-12'); await page.locator('#eaMonth').dispatchEvent('change');
        await page.waitForFunction(() => document.querySelector('#eaList').getAttribute('aria-busy') === 'false');
        assert(calls.some(c => c.query.from === '2025-12-01' && c.query.until === '2025-12-31'));
        await page.locator('[data-edit="' + rows[1].id + '"]').click();
        const beforeEdits = calls.length;
        for (let i = 0; i < 5; i++) { await page.locator('#eaAddShare').click(); await page.locator('[data-field="percent"]').nth(i).fill('20'); }
        assert.equal(await page.locator('[data-field="unit"]').first().locator('option').count(), 5);
        assert.equal(await page.locator('[data-field="code"]').first().locator('option').count(), 7);
        assert.equal(await page.locator('#eaPercent').innerText(), '100 %');
        assert.equal(calls.length, beforeEdits, 'Typing percentages should not query the server');
        assert(await page.locator('#eaConfirm').isEnabled());
        await page.screenshot({ path: path.join(root, 'preview/five-centers-desktop.png'), fullPage: true });
        await page.locator('[data-field="percent"]').first().fill('21'); assert(await page.locator('#eaConfirm').isDisabled());
        await page.locator('[data-field="percent"]').first().fill('20');
        await page.locator('#eaConfirm').click(); await page.waitForFunction(() => !document.querySelector('#eaEditor').open);
        assert.equal(saves[0][0].shares.length, 5);
        await page.locator('[data-edit="' + rows[1].id + '"]').click();
        await page.locator('#eaConfirm').click(); assert((await page.locator('#eaEditorError').innerText()).includes('motivo'));
        await page.locator('#eaNote').fill('Ajuste de prueba'); await page.locator('#eaHistory').click(); await page.locator('.ea-history-item').waitFor();
        const afterHistory = calls.length; await page.locator('#eaHistory').click(); assert.equal(calls.length, afterHistory, 'Repeated history should reuse loaded data');
        await page.locator('#eaConfirm').click(); await page.waitForFunction(() => !document.querySelector('#eaEditor').open);
        await page.locator('[data-select="' + rows[0].id + '"]').check(); await page.locator('#eaBulk').click(); await page.locator('#eaBulkConfirm').click(); await page.waitForFunction(() => !document.querySelector('#eaBulkDialog').open);
        assert.equal(saves.length, 3);
        await page.locator('[data-mode="history"]').click(); await page.locator('#eaNext').click(); await page.waitForFunction(() => document.querySelector('#eaPageLabel').textContent.includes('Página 2'));
        assert(calls.some(c => c.query.page === '2' && c.query.cookie));
        await page.locator('#eaPrev').click(); await page.waitForFunction(() => document.querySelector('#eaPageLabel').textContent.includes('Página 1'));
        await page.locator('#eaRules').click(); await page.locator('#eaNewRule').click(); await page.locator('#eaRuleName').fill('Oficina compartida'); await page.locator('#eaRuleCategory').selectOption('645250006');
        await page.locator('#eaAddShare').click(); await page.locator('[data-field="percent"]').fill('100'); await page.locator('#eaConfirm').click(); await page.waitForFunction(() => !document.querySelector('#eaEditor').open);
        assert(catalog.rules.some(r => r.name === 'Oficina compartida'));
        await page.setViewportSize({ width: 390, height: 844 });
        await page.locator('[data-edit="' + rows[2].id + '"]').click(); await page.locator('#eaAddShare').click(); await page.locator('[data-field="percent"]').fill('100');
        assert.equal(await page.locator('#eaEditor').evaluate(el => el.scrollWidth <= el.clientWidth + 1), true, 'Mobile editor must not overflow');
        await page.screenshot({ path: path.join(root, 'preview/mobile-editor.png'), fullPage: true });
        rejectSave = true; await page.locator('#eaConfirm').click(); await page.locator('#eaEditorError:not([hidden])').waitFor();
        assert.equal(await page.locator('[data-field="percent"]').inputValue(), '100'); assert(await page.locator('#eaEditor').evaluate(el => el.open));
        await page.locator('[data-close="eaEditor"]').click();
        assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth + 1), true, 'Mobile page must not overflow');
        assert.deepEqual(errors, []);
        fs.writeFileSync(path.join(root, 'preview/ui-results.json'), JSON.stringify({ passed: true, assertions: ['period-december', 'all-35-centers', 'zero-queries-on-edit', 'five-way-split', 'over-allocation-blocked', 'confirmed-adjustment-reason', 'cached-history', 'bulk-confirmation', 'server-pagination', 'reusable-rule', 'mobile-layout', 'conflict-preserves-input'], calls, saves: saves.length }, null, 2));
        console.log(JSON.stringify({ passed: true, errors, saves: saves.length, requests: calls.length }));
    } catch (error) { fs.writeFileSync(path.join(root, 'preview/overflow.json'), JSON.stringify(await page.evaluate(() => ({ width: innerWidth, scroll: document.documentElement.scrollWidth, nodes: [...document.querySelectorAll('body *')].map(e => ({ tag:e.tagName, id:e.id, cls:e.className, left:e.getBoundingClientRect().left, right:e.getBoundingClientRect().right, width:e.getBoundingClientRect().width })).filter(e => e.right > innerWidth + 1 || e.left < -1) })), null, 2)); await page.screenshot({ path: path.join(root, 'preview/failure.png'), fullPage: true }); throw error; }
    finally { await browser.close(); }
})().catch(e => { console.error(e); process.exitCode = 1; });

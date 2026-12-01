/* Expense review: one paged read per filter change; percentages calculate locally. */
(() => {
    'use strict';
    const $ = id => document.getElementById(id);
    if (!$('expenseApp')) return;
    const esc = value => String(value ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
    const money = n => new Intl.NumberFormat('es-CO', { style: 'currency', currency: 'COP', maximumFractionDigits: 2 }).format(n || 0);
    const percent = n => new Intl.NumberFormat('es-CO', { maximumFractionDigits: 2 }).format(n || 0) + ' %';
    const date = value => value ? new Intl.DateTimeFormat('es-CO', { timeZone: 'America/Bogota', day: '2-digit', month: 'short', year: 'numeric' }).format(new Date(value)) : 'Sin fecha';
    const isoDay = value => {
        const p = new Intl.DateTimeFormat('en', { timeZone: 'America/Bogota', year: 'numeric', month: '2-digit', day: '2-digit' }).formatToParts(new Date(value));
        return ['year', 'month', 'day'].map(k => p.find(x => x.type === k).value).join('-');
    };
    const monday = value => { const d = new Date(value + 'T12:00:00Z'); d.setUTCDate(d.getUTCDate() - (d.getUTCDay() + 6) % 7); return d.toISOString().slice(0, 10); };
    const statuses = { pending: 'Pendiente', automatic: 'Automático', draft: 'Borrador', confirmed: 'Confirmado', changed: 'Revisar cambio' };
    const state = { catalog: null, page: null, mode: 'week', pageNumber: 1, cookies: { 1: null }, selected: new Set(), request: null, loading: false, busy: false, editor: null, shares: [], initial: '', historyId: null };
    const token = $('expenseApp').querySelector('[name=__RequestVerificationToken]').value;
    const sum = shares => Math.round(shares.reduce((n, s) => n + Number(s.percent || 0), 0) * 100) / 100;
    const center = code => state.catalog?.centers.find(c => c.code === code);
    const unitLabel = code => state.catalog?.centers.find(c => c.code.startsWith(code.slice(0, 3) + '-'))?.unit || code;
    const centerLabel = code => center(code)?.name || (code.length === 3 ? unitLabel(code) + ' · Subdivisión pendiente' : code);
    const categoryOptions = (blank = 'Todas las categorías') => `<option value="">${esc(blank)}</option>` + Object.entries(state.catalog.categories).sort((a, b) => a[1].localeCompare(b[1], 'es')).map(([key, name]) => `<option value="${key}">${esc(name)}</option>`).join('');
    const eligible = row => row.hasBase && row.status !== 'confirmed' && row.saved?.status !== 'confirmed' && sum(row.shares) === 100 && row.shares.every(s => center(s.code));

    async function api(action, data, signal) {
        const options = { credentials: 'same-origin', headers: { 'Accept': 'application/json' }, signal, cache: 'no-store' };
        let url = '/ExpenseAllocation/' + action;
        if (data instanceof URLSearchParams) url += '?' + data;
        else if (data !== undefined) { options.method = 'POST'; options.headers['Content-Type'] = 'application/json'; options.headers.RequestVerificationToken = token; options.body = JSON.stringify(data); }
        const response = await fetch(url, options);
        if (response.redirected || !response.headers.get('content-type')?.includes('application/json')) throw new Error('La sesión expiró o no tienes acceso. Vuelve a abrir el módulo e inicia sesión.');
        const result = await response.json();
        if (!response.ok) throw new Error(result.message || 'No fue posible completar la operación. Actualiza y vuelve a intentar.');
        return result;
    }
    function message(text, kind = '') { $('eaMessage').textContent = text; $('eaMessage').className = 'ea-message ' + kind; $('eaMessage').hidden = !text; }
    function query() {
        const q = new URLSearchParams({ mode: state.mode, page: String(state.pageNumber) });
        if (state.mode === 'week') q.set('from', $('eaWeek').value);
        if (state.mode === 'period') { q.set('from', $('eaFrom').value); q.set('until', $('eaUntil').value); }
        if ($('eaSearch').value.trim()) q.set('search', $('eaSearch').value.trim());
        if ($('eaCategory').value) q.set('category', $('eaCategory').value);
        if ($('eaStatus').value) q.set('status', $('eaStatus').value);
        if (state.cookies[state.pageNumber]) q.set('cookie', state.cookies[state.pageNumber]);
        return q;
    }
    function resetPages() { state.pageNumber = 1; state.cookies = { 1: null }; state.selected.clear(); }
    async function load(initial = false, refresh = false) {
        initial = initial || !state.catalog;
        if (state.mode === 'period' && (!$('eaFrom').value || !$('eaUntil').value || $('eaFrom').value > $('eaUntil').value)) { message('Selecciona un período con fecha inicial anterior o igual a la final.', 'error'); return; }
        state.request?.abort(); const request = new AbortController(); state.request = request;
        state.loading = true; $('eaList').setAttribute('aria-busy', 'true'); $('eaPrev').disabled = $('eaNext').disabled = $('eaBulk').disabled = true;
        const q = query(); if (refresh) q.set('refresh', 'true');
        try {
            const result = await api(initial ? 'Bootstrap' : 'Page', q, request.signal);
            if (request !== state.request) return;
            if (initial) { const category = $('eaCategory').value; state.catalog = result.catalog; $('eaCategory').innerHTML = categoryOptions(); if (state.catalog.categories[category]) $('eaCategory').value = category; }
            state.page = initial ? result.page : result;
            state.cookies[state.pageNumber + 1] = state.page.cookie;
            state.selected.clear(); renderRows(); message('');
            const link = query(); link.delete('page'); link.delete('cookie'); history.replaceState(null, '', location.pathname + '?' + link);
        } catch (error) { if (error.name !== 'AbortError') { message(error.message, 'error'); if (!state.page) $('eaRows').innerHTML = '<tr><td colspan="7" class="ea-empty">No se pudieron cargar los gastos. Usa Actualizar para reintentar.</td></tr>'; } }
        finally { if (request === state.request) { state.loading = false; $('eaList').setAttribute('aria-busy', 'false'); updatePaging(); updateSelection(); } }
    }
    function distribution(shares, full = false) {
        if (!shares?.length) return '<span class="ea-muted">Por distribuir</span>';
        const groups = full ? shares.map(s => ({ code: s.code, name: centerLabel(s.code), percent: s.percent })) : Object.values(shares.reduce((a, s) => { const unit = s.code.slice(0, 3); a[unit] ||= { code: unit, name: unitLabel(unit), percent: 0 }; a[unit].percent += s.percent; return a; }, {}));
        return '<div class="ea-chips">' + groups.map(s => `<span class="ea-chip unit-${esc(s.code.slice(0, 3))}">${esc(s.name)} ${percent(s.percent)}</span>`).join('') + '</div><div class="ea-split-bar" aria-hidden="true">' + groups.map(s => `<span class="unit-${esc(s.code.slice(0, 3))}" style="width:${Math.max(0, Math.min(100, s.percent))}%"></span>`).join('') + '</div>';
    }
    function renderRows() {
        const page = state.page, rows = page.items;
        $('eaTotal').textContent = page.total < 0 ? '5.000+' : new Intl.NumberFormat('es-CO').format(page.total);
        $('eaPending').textContent = rows.filter(r => !['automatic', 'confirmed'].includes(r.status)).length;
        $('eaAutomatic').textContent = rows.filter(r => r.status === 'automatic').length;
        $('eaConfirmed').textContent = rows.filter(r => r.status === 'confirmed').length;
        $('eaListTitle').textContent = { week: 'Revisión semanal', history: 'Histórico de gastos', period: 'Gastos del período' }[state.mode];
        $('eaListHint').textContent = 'Los repartos automáticos también requieren tu confirmación.';
        $('eaRows').innerHTML = rows.length ? rows.map(r => `<tr data-id="${esc(r.id)}"><td class="ea-check"><input type="checkbox" data-select="${esc(r.id)}" aria-label="Seleccionar gasto ${esc(r.number)}" ${eligible(r) ? '' : 'disabled'} /></td><td><span class="ea-provider" title="${esc(r.provider)}">${esc(r.provider || 'Sin proveedor')}</span><span class="ea-document">${esc(r.number || 'Sin número')} · ${date(r.date)}</span></td><td><div class="ea-category">${esc(r.categoryName)}</div></td><td class="ea-money">${r.hasBase ? money(r.base) : 'Sin base'}</td><td><div class="ea-distribution" title="${esc(r.shares.map(s => centerLabel(s.code) + ': ' + percent(s.percent)).join(' · '))}">${distribution(r.shares)}</div></td><td><span class="ea-badge ${esc(r.status)}" title="${esc(r.reason)}">${statuses[r.status] || 'Pendiente'}</span></td><td><button type="button" class="ea-btn ea-quiet" data-edit="${esc(r.id)}">${r.status === 'confirmed' ? 'Ajustar' : 'Revisar'}</button></td></tr>`).join('') : '<tr><td colspan="7" class="ea-empty"><strong>No hay gastos en esta consulta</strong>Cambia la semana, el período o los filtros. El histórico permite consultar todos los registros.</td></tr>';
        updatePaging(); updateSelection();
    }
    function updatePaging() {
        const p = state.page;
        $('eaPrev').disabled = state.loading || state.pageNumber <= 1;
        $('eaNext').disabled = state.loading || !p?.hasMore;
        $('eaPageLabel').textContent = p ? `Página ${state.pageNumber} · ${p.items.length} gastos visibles · 25 por página` : '25 gastos por página';
    }
    function updateSelection() {
        const valid = state.page?.items.filter(eligible) || [];
        $('eaSelectedCount').textContent = state.selected.size;
        $('eaBulk').disabled = state.loading || state.busy || !state.selected.size;
        $('eaSelectAll').disabled = state.loading || !valid.length;
        $('eaSelectAll').checked = valid.length > 0 && valid.every(r => state.selected.has(r.id));
        $('eaSelectAll').indeterminate = state.selected.size > 0 && !$('eaSelectAll').checked;
        $('eaRows').querySelectorAll('[data-select]').forEach(box => { box.checked = state.selected.has(box.dataset.select); box.closest('tr').classList.toggle('ea-selected', box.checked); });
    }
    function setMode(mode, shouldLoad = true) {
        state.mode = mode;
        document.querySelectorAll('[data-mode]').forEach(b => b.setAttribute('aria-pressed', String(b.dataset.mode === mode)));
        $('eaWeekFields').hidden = mode !== 'week'; $('eaPeriodFields').hidden = mode !== 'period'; $('eaHistoryHint').hidden = mode !== 'history';
        resetPages(); if (shouldLoad) void load(!state.catalog);
    }
    function setMonth(value) { if (!/^\d{4}-\d{2}$/.test(value)) return; const [y, m] = value.split('-').map(Number); $('eaFrom').value = value + '-01'; $('eaUntil').value = value + '-' + new Date(Date.UTC(y, m, 0)).getUTCDate(); }

    function ruleFields(rule, row) {
        $('eaRuleCategory').innerHTML = categoryOptions('Cualquier categoría');
        $('eaRuleCategory').value = rule?.category ?? row?.category ?? '';
        $('eaRuleName').value = rule?.name || (row ? `${row.categoryName} · ${row.provider}`.slice(0, 180) : '');
        $('eaRuleNit').value = rule?.nit || row?.nit || '';
        $('eaRuleText').value = rule?.text || '';
        $('eaRuleFrom').value = rule?.from ? isoDay(rule.from) : '';
        $('eaRuleUntil').value = rule?.until ? isoDay(rule.until) : '';
        $('eaRulePriority').value = rule?.priority ?? 100;
        $('eaRuleActive').value = String(rule?.active ?? true);
    }
    function rulePayload() { return { id: state.editor?.rule?.id || null, eTag: state.editor?.rule?.eTag || null, name: $('eaRuleName').value.trim(), category: $('eaRuleCategory').value ? Number($('eaRuleCategory').value) : null, nit: $('eaRuleNit').value.trim(), text: $('eaRuleText').value.trim(), from: $('eaRuleFrom').value || null, until: $('eaRuleUntil').value || null, priority: Number($('eaRulePriority').value), active: $('eaRuleActive').value === 'true', shares: state.shares }; }
    function signature() { return JSON.stringify({ shares: state.shares, note: $('eaNote').value, saveRule: $('eaSaveRule').checked, rule: state.editor?.type === 'rule' || $('eaSaveRule').checked ? rulePayload() : null }); }
    function openEditor(row, rule) {
        state.editor = { type: row ? 'expense' : 'rule', row, rule }; state.historyId = null;
        state.shares = (row?.shares || rule?.shares || []).map(s => ({ code: s.code, percent: s.percent }));
        $('eaEditorEyebrow').textContent = row ? 'DISTRIBUIR GASTO' : 'REGLA AUTOMÁTICA';
        $('eaEditorTitle').textContent = row ? row.number || 'Gasto sin número' : rule ? 'Editar regla' : 'Crear regla';
        $('eaExpenseDetails').hidden = !row;
        if (row) $('eaExpenseDetails').innerHTML = `<div class="ea-expense-context"><strong>${esc(row.provider || 'Sin proveedor')}</strong><p>${esc(row.categoryName)} · NIT ${esc(row.nit || 'sin registrar')} · ${date(row.date)}</p><p>${esc(row.description || 'Sin concepto registrado')}</p><div class="ea-expense-values"><div><span>BASE A DISTRIBUIR</span><b>${row.hasBase ? money(row.base) : 'Sin valor registrado'}</b></div><div><span>IVA</span><b>${money(row.vat)}</b></div><div><span>TOTAL</span><b>${money(row.total)}</b></div></div></div><div class="ea-reason">${esc(row.reason)}</div>`;
        $('eaExpenseNotes').hidden = !row; $('eaRuleFields').hidden = !!row; $('eaSaveRule').checked = false; $('eaNote').value = '';
        $('eaNoteRequirement').textContent = row?.saved?.status === 'confirmed' ? 'obligatorio para explicar el ajuste' : 'opcional';
        $('eaHistory').hidden = !row?.revision; $('eaHistoryContent').hidden = true; $('eaHistoryContent').innerHTML = '';
        $('eaEditorError').hidden = true; $('eaDraft').hidden = !row;
        $('eaConfirm').textContent = row ? 'Enviar revisión' : 'Guardar regla';
        $('eaSaveHelp').textContent = row ? 'Enviar confirma la distribución y guarda la revisión.' : 'La regla propone repartos. La revisión final sigue siendo manual.';
        ruleFields(rule, row); renderShares(); state.initial = signature(); $('eaEditor').showModal();
    }
    function calculated() {
        const basis = state.editor?.row?.base || 0;
        const round = n => Math.sign(n) * Math.round((Math.abs(n) + Number.EPSILON) * 100) / 100;
        const amounts = state.shares.map(s => round(basis * s.percent / 100));
        if (amounts.length) { const largest = state.shares.reduce((best, s, i, all) => s.percent > all[best].percent ? i : best, 0); amounts[largest] = round(amounts[largest] + round(basis * sum(state.shares) / 100) - amounts.reduce((a, b) => a + b, 0)); }
        return amounts;
    }
    function renderShares() {
        const units = [...new Map(state.catalog.centers.map(c => [c.code.slice(0, 3), c.unit])).entries()];
        $('eaShares').innerHTML = state.shares.length ? state.shares.map((s, i) => {
            const unit = s.code.slice(0, 3);
            return `<div class="ea-share unit-${esc(unit)}" data-share="${i}"><label>Centro de costo<select class="ea-share-unit" data-field="unit" aria-label="Centro de costo ${i + 1}">${units.map(([code, name]) => `<option value="${code}" ${code === unit ? 'selected' : ''}>${esc(name)}</option>`).join('')}</select></label><label>Subdivisión<select data-field="code" aria-label="Subdivisión ${i + 1}">${!center(s.code) ? `<option value="${esc(unit)}" selected>Pendiente</option>` : ''}${state.catalog.centers.filter(c => c.code.startsWith(unit + '-')).map(c => `<option value="${esc(c.code)}" ${c.code === s.code ? 'selected' : ''}>${esc(c.area)} · ${esc(c.code)}</option>`).join('')}</select></label><label>Porcentaje<input data-field="percent" type="number" min="0" max="100" step="0.01" value="${s.percent}" aria-label="Porcentaje ${i + 1}" /></label><output class="ea-share-amount" aria-label="Valor calculado ${i + 1}"></output><button type="button" class="ea-remove" data-remove="${i}" aria-label="Quitar destino ${i + 1}">×</button></div>`;
        }).join('') : '<p class="ea-muted ea-empty">Agrega un destino para empezar a distribuir.</p>';
        $('eaAddShare').disabled = state.shares.length >= state.catalog.centers.length || state.busy;
        updateAmounts();
    }
    function updateAmounts() {
        const total = sum(state.shares), amounts = calculated(), duplicate = new Set(state.shares.map(s => s.code)).size !== state.shares.length, unresolved = state.shares.some(s => !center(s.code));
        $('eaShares').querySelectorAll('.ea-share-amount').forEach((node, i) => node.textContent = state.editor.type === 'rule' ? '' : money(amounts[i]));
        $('eaPercent').textContent = percent(total); $('eaProgress').setAttribute('aria-valuenow', String(total)); $('eaProgress').firstElementChild.style.width = Math.max(0, Math.min(100, total)) + '%';
        $('eaProgress').parentElement.classList.toggle('ea-complete', total === 100 && !duplicate && !unresolved);
        $('eaProgress').parentElement.classList.toggle('ea-invalid', total > 100 || duplicate);
        $('eaRemaining').textContent = duplicate ? 'Hay destinos repetidos. Unifica sus porcentajes.' : unresolved ? 'Selecciona las subdivisiones para confirmar.' : total === 100 ? 'Distribución completa. Lista para confirmar.' : total > 100 ? `El reparto excede el total en ${percent(total - 100)}.` : `Falta distribuir ${percent(100 - total)}.`;
        const valid = !duplicate && state.shares.every(s => Number.isFinite(s.percent) && s.percent >= 0 && s.percent <= 100 && Math.abs(s.percent * 100 - Math.round(s.percent * 100)) < 0.00001);
        $('eaConfirm').disabled = state.busy || total !== 100 || !valid || unresolved || state.editor.row?.hasBase === false;
        $('eaDraft').disabled = state.busy || total > 100 || !valid || state.editor.row?.hasBase === false;
    }
    function closeDialog(id) { if (state.busy) return; if (id === 'eaEditor' && signature() !== state.initial && !window.confirm('Tienes cambios sin guardar. ¿Quieres cerrar y descartarlos?')) return; $(id).close(); }
    function editorError(error) { $('eaEditorError').textContent = error.message || String(error); $('eaEditorError').hidden = false; $('eaEditorError').scrollIntoView({ block: 'nearest' }); }
    function busy(value) { state.busy = value; $('eaEditorForm').querySelectorAll('input,select,textarea,button').forEach(el => el.disabled = value); $('eaBulkConfirm').disabled = value; if (!value && state.editor) { updateAmounts(); $('eaAddShare').disabled = state.shares.length >= state.catalog.centers.length; } updateSelection(); }
    function applySaved(items) {
        const updated = new Map(items.map(r => [r.id, r])); state.page.items = state.page.items.map(r => updated.get(r.id) || r);
        if ($('eaStatus').value === 'pending') { const removed = state.page.items.filter(r => updated.has(r.id) && r.status === 'confirmed').length; state.page.items = state.page.items.filter(r => !(updated.has(r.id) && r.status === 'confirmed')); if (state.page.total >= 0) state.page.total -= removed; }
        if ($('eaStatus').value === 'confirmed') { const removed = state.page.items.filter(r => updated.has(r.id) && r.status !== 'confirmed').length; state.page.items = state.page.items.filter(r => !(updated.has(r.id) && r.status !== 'confirmed')); if (state.page.total >= 0) state.page.total -= removed; }
        state.selected.clear(); renderRows();
    }
    async function save(confirm) {
        if (state.busy) return;
        const isRule = state.editor.type === 'rule', row = state.editor.row;
        if (row?.saved?.status === 'confirmed' && $('eaNote').value.trim().length < 3) { editorError('Escribe el motivo del ajuste de esta distribución confirmada.'); $('eaNote').focus(); return; }
        if ((isRule || $('eaSaveRule').checked) && $('eaRuleName').value.trim().length < 3) { editorError('Escribe un nombre para la regla.'); $('eaRuleName').focus(); return; }
        busy(true); $('eaEditorError').hidden = true;
        try {
            if (isRule) { state.catalog = await api('Rule', rulePayload()); $('eaEditor').close(); renderRuleList(); await load(); message('Regla guardada. Las propuestas pendientes se actualizaron.', 'success'); }
            else {
                const result = await api('Save', [{ id: row.id, eTag: row.eTag, confirm, note: $('eaNote').value.trim(), shares: state.shares, rule: $('eaSaveRule').checked ? rulePayload() : null }]);
                applySaved(result.items); $('eaEditor').close();
                if ($('eaSaveRule').checked) { state.catalog = await api('Catalog'); await load(); }
                message(confirm ? 'Revisión enviada. La distribución quedó confirmada.' : 'Borrador guardado. Puedes completarlo más adelante.', 'success');
            }
        } catch (error) { editorError(error); }
        finally { busy(false); }
    }
    function renderRuleList() {
        $('eaRulesContent').innerHTML = state.catalog.rules.length ? state.catalog.rules.map(rule => `<article class="ea-rule-card ${rule.active ? '' : 'ea-inactive'}"><div><h3>${esc(rule.name)} ${rule.active ? '' : '· Inactiva'}</h3><p>${esc(rule.category ? state.catalog.categories[rule.category] : 'Cualquier categoría')}${rule.nit ? ' · NIT ' + esc(rule.nit) : ''}${rule.text ? ' · Concepto: ' + esc(rule.text) : ''}</p>${distribution(rule.shares, true)}<small>Prioridad ${rule.priority} · ${rule.from ? 'Desde ' + date(rule.from) : 'Sin fecha inicial'}${rule.until ? ' · Hasta ' + date(rule.until) : ''}</small></div><button class="ea-btn" type="button" data-rule="${esc(rule.id)}">Editar</button></article>`).join('') : '<p class="ea-empty">Aún no hay reglas. Crea una para proponer automáticamente los repartos de gastos repetitivos.</p>';
    }
    async function showHistory() {
        const id = state.editor.row.id; $('eaHistoryContent').hidden = false;
        if (state.historyId === id) return;
        $('eaHistoryContent').textContent = 'Cargando revisiones…';
        try {
            const result = await api('History', new URLSearchParams({ id }));
            if (state.editor.row?.id !== id) return;
            state.historyId = id;
            $('eaHistoryContent').innerHTML = result.length ? '<p class="ea-muted">Últimas 20 revisiones.</p>' + result.map(({ snapshot: s }) => `<article class="ea-history-item"><strong>Revisión ${s.revision} · ${statuses[s.status] || s.status}</strong><p>${esc(s.author)} · ${date(s.reviewedAt)} · ${new Date(s.reviewedAt).toLocaleTimeString('es-CO', { timeZone: 'America/Bogota', hour: '2-digit', minute: '2-digit' })}</p><p>Base ${money(s.base)}</p>${distribution(s.shares, true)}${s.note ? '<p>' + esc(s.note) + '</p>' : ''}</article>`).join('') : '<p class="ea-muted">No hay revisiones anteriores.</p>';
        } catch (error) { $('eaHistoryContent').textContent = error.message; }
    }
    async function bulkSave() {
        if (state.busy) return; busy(true); $('eaBulkError').hidden = true;
        try {
            const rows = state.page.items.filter(r => state.selected.has(r.id) && eligible(r));
            const result = await api('Save', rows.map(r => ({ id: r.id, eTag: r.eTag, confirm: true, note: '', shares: r.shares })));
            applySaved(result.items); $('eaBulkDialog').close(); message(`${result.items.length} gastos confirmados. La revisión quedó registrada.`, 'success');
        } catch (error) { $('eaBulkError').textContent = error.message; $('eaBulkError').hidden = false; }
        finally { busy(false); }
    }

    document.querySelectorAll('[data-mode]').forEach(b => b.addEventListener('click', () => setMode(b.dataset.mode)));
    document.querySelectorAll('[data-close]').forEach(b => b.addEventListener('click', () => closeDialog(b.dataset.close)));
    ['eaEditor', 'eaRuleList', 'eaBulkDialog'].forEach(id => $(id).addEventListener('cancel', e => { e.preventDefault(); closeDialog(id); }));
    $('eaRefresh').addEventListener('click', () => { resetPages(); void load(!state.catalog, true); });
    $('eaWeek').addEventListener('change', () => { if ($('eaWeek').value) { $('eaWeek').value = monday($('eaWeek').value); resetPages(); void load(); } });
    $('eaMonth').addEventListener('change', () => { setMonth($('eaMonth').value); resetPages(); void load(); });
    $('eaApplyPeriod').addEventListener('click', () => { resetPages(); void load(); });
    let debounce; $('eaSearch').addEventListener('input', () => { clearTimeout(debounce); debounce = setTimeout(() => { resetPages(); void load(); }, 350); });
    ['eaCategory', 'eaStatus'].forEach(id => $(id).addEventListener('change', () => { resetPages(); void load(); }));
    $('eaPrev').addEventListener('click', () => { state.pageNumber--; void load(); });
    $('eaNext').addEventListener('click', () => { state.pageNumber++; void load(); });
    $('eaSelectAll').addEventListener('change', e => { state.selected = new Set(e.target.checked ? state.page.items.filter(eligible).map(r => r.id) : []); updateSelection(); });
    $('eaRows').addEventListener('change', e => { const id = e.target.dataset.select; if (id) { if (e.target.checked) state.selected.add(id); else state.selected.delete(id); updateSelection(); } });
    $('eaRows').addEventListener('click', e => { const id = e.target.closest('[data-edit]')?.dataset.edit; if (id) openEditor(state.page.items.find(r => r.id === id)); });
    $('eaRules').addEventListener('click', () => { if (!state.catalog) return; renderRuleList(); $('eaRuleList').showModal(); });
    $('eaNewRule').addEventListener('click', () => { $('eaRuleList').close(); openEditor(); });
    $('eaRulesContent').addEventListener('click', e => { const id = e.target.closest('[data-rule]')?.dataset.rule; if (id) { $('eaRuleList').close(); openEditor(null, state.catalog.rules.find(r => r.id === id)); } });
    $('eaSaveRule').addEventListener('change', e => { $('eaRuleFields').hidden = !e.target.checked; if (e.target.checked) $('eaRuleName').focus(); });
    $('eaAddShare').addEventListener('click', () => { const code = state.catalog.centers.find(c => c.code.endsWith('-01') && !state.shares.some(s => s.code === c.code))?.code || state.catalog.centers.find(c => !state.shares.some(s => s.code === c.code))?.code; if (code) { state.shares.push({ code, percent: 0 }); renderShares(); $('eaShares').lastElementChild.querySelector('select').focus(); } });
    $('eaShares').addEventListener('input', e => { if (e.target.dataset.field !== 'percent') return; const index = Number(e.target.closest('[data-share]').dataset.share); state.shares[index].percent = Number(e.target.value); updateAmounts(); });
    $('eaShares').addEventListener('change', e => { const field = e.target.dataset.field; if (!['unit', 'code'].includes(field)) return; const index = Number(e.target.closest('[data-share]').dataset.share); if (field === 'unit') { const suffix = state.shares[index].code.slice(3); state.shares[index].code = suffix ? state.catalog.centers.find(c => c.code === e.target.value + suffix)?.code || e.target.value : e.target.value; } else state.shares[index].code = e.target.value; renderShares(); });
    $('eaShares').addEventListener('click', e => { const button = e.target.closest('[data-remove]'); if (button) { state.shares.splice(Number(button.dataset.remove), 1); renderShares(); } });
    $('eaEditorForm').addEventListener('submit', e => { e.preventDefault(); if (!$('eaConfirm').disabled) void save(true); });
    $('eaDraft').addEventListener('click', () => void save(false)); $('eaHistory').addEventListener('click', () => void showHistory());
    $('eaBulk').addEventListener('click', () => { const rows = state.page.items.filter(r => state.selected.has(r.id)); $('eaBulkDescription').textContent = `Vas a confirmar ${rows.length} gastos con una base total de ${money(rows.reduce((n, r) => n + r.base, 0))}. Todos tienen un reparto del 100 %.`; $('eaBulkError').hidden = true; $('eaBulkDialog').showModal(); });
    $('eaBulkConfirm').addEventListener('click', () => void bulkSave());
    window.addEventListener('beforeunload', e => { if ($('eaEditor').open && signature() !== state.initial) { e.preventDefault(); e.returnValue = ''; } });
    const initial = new URLSearchParams(location.search), today = isoDay(new Date());
    $('eaWeek').value = /^\d{4}-\d{2}-\d{2}$/.test(initial.get('from') || '') && initial.get('mode') === 'week' ? monday(initial.get('from')) : monday(today);
    $('eaMonth').value = today.slice(0, 7); setMonth($('eaMonth').value);
    if (initial.get('mode') === 'period') { if (initial.get('from')) $('eaFrom').value = initial.get('from'); if (initial.get('until')) $('eaUntil').value = initial.get('until'); $('eaMonth').value = $('eaFrom').value.slice(0, 7); }
    $('eaSearch').value = initial.get('search') || ''; $('eaStatus').value = ['pending', 'confirmed'].includes(initial.get('status')) ? initial.get('status') : '';
    if (/^\d+$/.test(initial.get('category') || '')) { const option = new Option('Categoría seleccionada', initial.get('category'), true, true); $('eaCategory').add(option); }
    setMode(['week', 'history', 'period'].includes(initial.get('mode')) ? initial.get('mode') : 'week', false);
    void load(true);
})();

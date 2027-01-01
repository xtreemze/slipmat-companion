import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import test from 'node:test';
import vm from 'node:vm';

const html = await readFile(new URL('../Configuration/configPage.html', import.meta.url), 'utf8');
const source = html.slice(html.indexOf('function musicHeaders('), html.indexOf('var MusicCatalog =')) + html.match(/var MusicManagement = \(function\(\) \{[\s\S]*?^            \}\)\(\);/m)[0];
const sha256 = 'a'.repeat(64);
const fresh = { state: 'new', sha256, reviewId: 'staged' };
const ready = { Ready: true, Destination: 'cloud:Music', Binding: 'saved', History: [] };

class Element {
    children = [];
    handlers = {};
    value = '';
    dataset = {};
    addEventListener(name, callback) { this.handlers[name] = callback; }
    append(...items) { this.children.push(...items); }
    replaceChildren() { this.children = []; }
    setAttribute(name, value) { this[name] = value; }
    isConnected = true;
    contains() { return false; }
    focus() {}
    click() { return this.handlers.click(); }
}

function fixture(reply, globals = {}) {
    const calls = [];
    const elements = new Map(Array.from(html.matchAll(/id="Music(\w+)"/g), match => [match[1], new Element()]));
    const field = name => elements.get(name);
    const page = new Element();
    const querySelector = selector => selector === '#AudioGatewayConfigPage' ? page : field(selector.slice('#Music'.length));
    field('Management').querySelector = querySelector;
    const context = vm.createContext({
        ...globals,
        document: { querySelector, createElement: () => new Element() },
        CloudPersistedProfileIds: new Set(['music']), CloudActiveProfileId: 'music',
        URL, location: { href: 'https://test.invalid/' },
        ApiClient: {
            getUrl: (path, params) => '/' + path + '?' + new URLSearchParams(params),
            serverAddress: () => 'https://test.invalid', setRequestHeaders: headers => { headers.Authorization = 'MediaBrowser synthetic'; }
        },
        fetch: async (url, options) => {
            const action = url.pathname.split('/').pop();
            const call = { action, ...Object.fromEntries(url.searchParams), options };
            calls.push(call);
            const data = await reply(call);
            return { ok: !data.code, json: async () => data };
        }
    });
    vm.runInContext(source, context);
    context.MusicManagement.reset();
    function choose(...names) {
        field('Files').files = names.map(name => ({ name, size: 12 }));
        field('Files').handlers.change();
    }
    function confirm() {
        field('Exclusive').checked = true;
        field('Exclusive').handlers.change();
    }
    return { calls, context, field, choose, confirm, page };
}

test('review sends original bytes, import requires confirmation and only consumes approved new objects', async () => {
    const { field, choose, calls, confirm } = fixture(({ action, path }) => {
        if (action === 'status') return ready;
        if (action === 'review') return path.endsWith('new.flac') ? fresh : { State: path.split('/').pop().split('.')[0] };
        return { State: 'imported', RefreshQueued: true };
    });
    await field('Check').click();
    field('Prefix').value = 'Cafe\u0301/Album';
    choose('new.flac', 'duplicate.mp3', 'conflict.jpg', 'case-conflict.lrc', 'hidden.exe');
    await field('Review').click();
    assert.equal(calls.length, 5);
    assert.equal(calls[1].options.body, field('Files').files[0]);
    assert.ok(calls.every(call => call.options.headers.Authorization === 'MediaBrowser synthetic'));
    assert.equal(calls[1].options.headers['Content-Type'], 'application/octet-stream');
    assert.equal(calls[1].options.redirect, 'error');
    assert.equal(calls[1].path, 'Café/Album/new.flac');
    assert.equal(field('Import').disabled, true);
    await field('Import').click();
    assert.equal(calls.length, 5);
    confirm();
    await field('Import').click();
    assert.deepEqual(calls.map(c => c.action), ['status', 'review', 'review', 'review', 'review', 'import', 'status']);
    const { options, ...params } = calls[5];
    assert.deepEqual(params, { action: 'import', projectionId: 'music', binding: 'saved',
        path: calls[1].path, sha256, reviewId: 'staged', exclusiveWriter: 'true' });
    assert.equal(options.body, undefined);
    assert.match(field('Progress').textContent, /1 imported/);
});

test('editing a reviewed path revokes consent and discards staged bytes', async () => {
    const { field, choose, calls, confirm } = fixture(({ action }) => action === 'status' ? ready : fresh);
    await field('Check').click();
    choose('one.flac');
    await field('Review').click();
    confirm();
    const input = field('Rows').children[0].children[0].children[0];
    input.value = 'two.flac';
    input.handlers.input();
    assert.equal(field('Exclusive').checked, false);
    assert.equal(field('Import').disabled, true);
    assert.equal(calls.at(-1).action, 'discard');
    assert.equal(calls.at(-1).reviewId, 'staged');
    await field('Review').click();
    assert.equal(calls.at(-1).path, 'two.flac');
});

test('a late review cannot authorize a different profile', async () => {
    let finish;
    const { field, choose, context, calls } = fixture(({ action }) =>
        action === 'review' ? new Promise(resolve => { finish = resolve; }) : ready);
    await field('Check').click();
    choose('new.wav');
    const pending = field('Review').click();
    context.CloudActiveProfileId = 'other';
    context.MusicManagement.reset();
    finish(fresh);
    await pending;
    assert.equal(field('Batch').disabled, true);
    assert.equal(field('Rows').children.length, 0);
    assert.equal(calls.at(-1).action, 'discard');
});

test('same-batch case collisions are rejected before uploading', async () => {
    const { field, choose, calls } = fixture(() => ready);
    await field('Check').click();
    choose('one.flac', 'ONE.FLAC');
    await field('Review').click();
    assert.match(field('Progress').textContent, /distinct path/);
    assert.equal(calls.length, 1);
});

test('unknown failures never expose provider diagnostics and retry targets only failed files', async () => {
    let attempt = 0;
    const { field, choose, calls } = fixture(({ action, path }) => {
        if (action === 'status') return ready;
        if (path === 'second.wav' && !attempt++) return { code: 'https://provider.invalid/?secret' };
        return fresh;
    });
    await field('Check').click();
    choose('one.flac', 'second.wav');
    await field('Review').click();
    assert.equal(field('Import').disabled, true);
    assert.doesNotMatch(field('Rows').children[1].children[1].textContent, /secret/);
    await field('Review').click();
    assert.deepEqual(calls.filter(c => c.action === 'review').map(c => c.path), ['one.flac', 'second.wav', 'second.wav']);
});

test('a redirected server origin cannot receive admin credentials', async () => {
    const { field, context, calls } = fixture(() => ready);
    context.ApiClient.getUrl = () => 'https://unrelated.invalid/';
    await field('Check').click();
    assert.equal(calls.length, 0);
    assert.equal(field('Batch').disabled, true);
});

test('folder case aliases cannot create a partially committed album', async () => {
    const { field, choose, calls } = fixture(() => ready);
    await field('Check').click();
    choose('Album/one.flac', 'album/two.flac');
    await field('Review').click();
    assert.match(field('Progress').textContent, /consistent folder capitalization/);
    assert.equal(calls.length, 1);
});

test('same audio content under two new names requires choosing a single copy', async () => {
    const { field, choose, confirm } = fixture(({ action }) => action === 'status' ? ready : fresh);
    await field('Check').click();
    choose('one.flac', 'two.flac');
    await field('Review').click();
    confirm();
    assert.equal(field('Import').disabled, true);
    assert.match(field('Summary').textContent, /Same audio file/);
    field('Rows').children[0].children[2].click();
    confirm();
    assert.equal(field('Import').disabled, false);
});

test('retry after partial success cannot send a verified upload twice', async () => {
    let count = 0;
    const { field, choose, confirm, calls } = fixture(({ action, path }) => {
        if (action === 'status') return ready;
        if (action === 'review') return { ...fresh, reviewId: path, sha256: path === 'a.mp3' ? sha256 : 'b'.repeat(64) };
        if (action === 'import' && ++count === 2) return { code: 'writer-busy' };
        return { state: 'imported', refreshQueued: true };
    });
    await field('Check').click();
    choose('a.mp3', 'b.mp3');
    await field('Review').click();
    confirm();
    await field('Import').click();
    assert.equal(field('Import').disabled, true);
    assert.equal(field('Prefix').disabled, true);
    await field('Review').click();
    confirm();
    await field('Import').click();
    assert.deepEqual(calls.filter(c => c.action === 'import').map(c => c.path), ['a.mp3', 'b.mp3', 'b.mp3']);
});

test('folder drop keeps relative paths through multiple directory reads', async () => {
    const { field, calls } = fixture(({ action }) => action === 'status' ? ready : fresh);
    await field('Check').click();
    const batches = ['one.flac', 'cover.jpg'].map(name => [{
        isFile: true, fullPath: '/Album/' + name,
        file: resolve => resolve({ name, size: 15 })
    }]);
    const directory = { createReader: () => ({ readEntries: resolve => resolve(batches.shift() || []) }) };
    field('Drop').handlers.drop({
        preventDefault() {}, dataTransfer: { items: [{ webkitGetAsEntry: () => directory }], files: [] }
    });
    await new Promise(resolve => setImmediate(resolve));
    await field('Review').click();
    assert.deepEqual(calls.filter(c => c.action === 'review').map(c => c.path), ['Album/one.flac', 'Album/cover.jpg']);
    assert.doesNotMatch(field('Summary').textContent, /Same audio/);
});

test('keep both proposes a new name but cannot publish without another review', async () => {
    const { field, choose, calls } = fixture(({ action, path }) => {
        if (action === 'status') return ready;
        return path === 'Artist/track.flac' ? { state: 'conflict' } : fresh;
    });
    await field('Check').click();
    choose('Artist/track.flac');
    await field('Review').click();
    const row = field('Rows').children[0];
    row.children[3].click();
    assert.equal(row.children[0].children[0].value, 'Artist/track (alternate).flac');
    assert.equal(field('Import').disabled, true);
    assert.equal(calls.length, 2);
    await field('Review').click();
    assert.equal(calls.at(-1).path, 'Artist/track (alternate).flac');
    assert.equal(field('Import').disabled, true);
});

const incomingFile = name => ({ name, kind: 'file', getFile: async () => ({ name, size: 12, lastModified: 1 }) });
const incomingFolder = (name, children) => ({ name, kind: 'directory', values: async function* () { yield* children; } });

function inbox(entries, reply = () => ready) {
    const timers = new Map(), events = new Map(), choices = [];
    const result = fixture(reply, {
        showDirectoryPicker: async options => {
            choices.push(options.mode);
            return incomingFolder('Inbox', entries);
        },
        addEventListener: (key, fn) => events.set(key, fn),
        removeEventListener: key => events.delete(key),
        setTimeout: (fn, delay) => { timers.set(fn, delay); return fn; },
        clearTimeout: fn => timers.delete(fn)
    });
    async function tick(delay = 45000) {
        const [fn, ms] = timers.entries().next().value;
        assert.equal(ms, delay);
        timers.delete(fn);
        await fn();
    }
    return { ...result, choices, tick, events, timers };
}

test('incoming folder uses explicit read-only access and queues only supported, unseen files locally', async () => {
    const entries = [incomingFolder('Album', [incomingFile('song.flac')]), incomingFile('art.exe'),
        incomingFolder('.hidden', [incomingFile('song.flac')]), incomingFile('.hidden.mp3')];
    const { field, calls, choices, tick, timers, events, context } = inbox(entries);
    await field('Check').click();
    assert.equal(choices.length, 0);
    await field('WatchStart').click();
    assert.deepEqual(choices, ['read']);
    assert.equal(field('Rows').children.length, 1);
    assert.equal(field('Rows').children[0].children[0].children[0].value, 'Album/song.flac');
    field('Clear').click();
    await tick();
    assert.equal(field('Rows').children.length, 0);
    entries.push(incomingFile('two.wav'));
    context.document.hidden = true;
    await tick();
    assert.equal(field('Rows').children.length, 0);
    context.document.hidden = false;
    await tick();
    assert.equal(field('Rows').children.length, 1);
    field('WatchStop').click();
    assert.equal(timers.size, 0);
    assert.equal(events.size, 0);
    assert.deepEqual(calls.map(c => c.action), ['status']);
});

test('stale reads after stop, navigation, timeout or profile switch never populate the queue', async () => {
    for (const stop of ['stop', 'pagehide', 'viewhide', 'reset', 'timeout']) {
        let finish;
        const { field, page, events, context, tick, timers } = inbox([{
            kind: 'file', name: 'slow.wav', getFile: () => new Promise(resolve => { finish = resolve; })
        }]);
        await field('Check').click();
        const started = field('WatchStart').click();
        await new Promise(resolve => setImmediate(resolve));
        if (stop === 'stop') field('WatchStop').click();
        if (stop === 'pagehide') events.get('pagehide')();
        if (stop === 'viewhide') page.handlers.viewhide();
        if (stop === 'reset') context.MusicManagement.reset();
        if (stop === 'timeout') await tick(15000);
        finish({ size: 100, lastModified: 1, name: 'slow.wav' });
        await started;
        assert.equal(timers.size, 0);
        assert.equal(field('Rows').children.length, 0);
    }
});

test('incoming folder has a bounded scan and a manual fallback on unsupported browsers', async () => {
    const { field, timers } = inbox(Array.from({ length: 501 }, () => incomingFile('skip.exe')));
    await field('Check').click();
    await field('WatchStart').click();
    assert.equal(timers.size, 0);
    assert.match(field('WatchStatus').textContent, /500 entries/);
    const unsupported = fixture(() => ready);
    await unsupported.field('Check').click();
    assert.equal(unsupported.field('WatchStart').disabled, true);
    assert.match(unsupported.field('WatchStatus').textContent, /Choose folder/);
});

test('incoming checks pause during review and adding a later file resets approval', async () => {
    let finish;
    const entries = [incomingFile('first.wav')];
    const { field, tick, confirm } = inbox(entries, ({ action }) => action === 'status'
        ? ready : new Promise(resolve => { finish = resolve; }));
    await field('Check').click();
    await field('WatchStart').click();
    const reviewing = field('Review').click();
    entries.push(incomingFile('second.wav'));
    await tick();
    assert.equal(field('Rows').children.length, 1);
    finish(fresh);
    await reviewing;
    confirm();
    assert.equal(field('Import').disabled, false);
    await tick();
    assert.equal(field('Rows').children.length, 2);
    assert.equal(field('Import').disabled, true);
    assert.equal(field('Exclusive').checked, false);
});

test('pressing Enter in an import field never submits the outer settings form', () => {
    const { field } = fixture(() => ready);
    let prevented = false;
    field('Management').handlers.keydown({
        key: 'Enter', target: { tagName: 'INPUT' }, preventDefault() { prevented = true; }
    });
    assert.equal(prevented, true);
});

function catalogFixture(example) {
    const fields = new Map(Array.from(html.matchAll(/id="Catalog(\w+)"/g), match => [match[1], new Element()]));
    const field = name => fields.get(name);
    const editor = new Element();
    editor.querySelector = selector => field(selector.slice('#Catalog'.length));
    field('Versions').replaceChildren = function (...children) { this.children = children; };
    const calls = [];
    const item = example || { id: 'example', title: 'Current', revision: 'v2', track: 2, year: null,
        path: 'Artist/Test.wav', snapshots: [{ title: 'Earlier', track: 1, year: 2001, utc: '2026-01-01' }] };
    const context = vm.createContext({
        document: { querySelector: () => editor, createElement: () => Object.assign(new Element(), { style: {} }) },
        Option: class { constructor(text, value) { this.text = text; this.value = value; } },
        CloudPersistedProfileIds: new Set(['music']), CloudActiveProfileId: 'music',
        URL, location: { href: 'https://test.invalid/' },
        ApiClient: { serverAddress: () => 'https://test.invalid', getUrl: (path, params) => '/' + path + '?' + new URLSearchParams(params),
            setRequestHeaders: h => { h.Authorization = 'MediaBrowser synthetic'; } },
        fetch: async (url, opts) => {
            calls.push({ ...opts, query: Object.fromEntries(url.searchParams) });
            return { ok: true, json: async () => opts.method === 'GET' ? [item] : { ...item, ...JSON.parse(opts.body) } };
        }
    });
    vm.runInContext(html.slice(html.indexOf('function musicHeaders('), html.indexOf('var MusicManagement =')), context);
    field('Kind').value = 'track';
    context.MusicCatalog.reset();
    return { calls, field };
}

test('catalog previews a prior revision and saves only explicit fields through host authorization', async () => {
    const { calls, field } = catalogFixture();
    field('Query').value = 'Test';
    await field('Search').click();
    field('Results').children[0].click();
    assert.equal(field('Title').value, 'Current');
    field('Versions').value = '0';
    field('Versions').handlers.change();
    assert.equal(field('Title').value, 'Earlier');
    assert.equal(calls.length, 1);
    await field('Save').click();
    assert.equal(calls[1].headers.Authorization, 'MediaBrowser synthetic');
    assert.deepEqual(JSON.parse(calls[1].body), { projectionId: 'music', id: 'example', revision: 'v2',
        title: 'Earlier', track: 1, year: 2001 });
    assert.match(field('Message').textContent, /Saved to Jellyfin/);
});

test('album search and revision preview preserve the album ID and omit individual track edits', async () => {
    const { field, calls } = catalogFixture({
        id: 'album', title: 'Album name', album: 'Album name', artist: 'Artist', year: 2005,
        revision: 'v3', path: 'Artist/Folder', track: null,
        snapshots: [{ title: 'Previous name', track: null, year: 2004, utc: '2026-01-02' }]
    });
    field('Kind').value = 'album';
    field('Kind').handlers.change();
    field('Query').value = 'Album';
    await field('Search').click();
    assert.deepEqual(calls[0].query, { projectionId: 'music', query: 'Album', albumEdit: 'true' });
    const result = field('Results').children[0];
    assert.equal(result.textContent, 'Album name · Artist · 2005 · Artist/Folder');
    result.click();
    assert.equal(field('TrackField').hidden, true);
    assert.equal(field('Track').disabled, true);
    assert.equal(field('TitleLabel').textContent, 'Album title');
    assert.equal(field('Protection').hidden, false);
    assert.equal(field('ProtectAlbumEdits').checked, true);
    field('Versions').value = '0';
    field('Versions').handlers.change();
    assert.equal(field('Title').value, 'Previous name');
    assert.equal(field('Year').value, '2004');
    field('Track').value = '999';
    field('Year').value = 'invalid';
    await field('Save').click();
    assert.equal(calls.length, 1);
    field('Year').value = '2004';
    await field('Save').click();
    assert.deepEqual(JSON.parse(calls[1].body), { projectionId: 'music', id: 'album', revision: 'v3',
        title: 'Previous name', track: null, year: 2004, albumEdit: true, protectAlbumEdits: true });
    assert.match(field('Message').textContent, /Saved to Jellyfin/);
});

test('album protection can be turned off without changing the album, then enabled again', async () => {
    const { field, calls } = catalogFixture({ id: 'album', title: 'Saved', revision: 'v1', path: 'Folder',
        year: 2008, protectAlbumEdits: true });
    field('Kind').value = 'album';
    field('Kind').handlers.change();
    field('Query').value = 'Saved';
    await field('Search').click();
    field('Results').children[0].click();
    assert.equal(field('ProtectAlbumEdits').checked, true);
    field('ProtectAlbumEdits').checked = false;
    await field('Save').click();
    assert.deepEqual(JSON.parse(calls[1].body), { projectionId: 'music', id: 'album', revision: 'v1',
        title: 'Saved', track: null, year: 2008, albumEdit: true, protectAlbumEdits: false });
    assert.equal(field('ProtectAlbumEdits').checked, false);
    assert.match(field('Message').textContent, /Future refreshes can replace/);
    field('ProtectAlbumEdits').checked = true;
    await field('Save').click();
    assert.equal(JSON.parse(calls[2].body).protectAlbumEdits, true);
    assert.match(field('Message').textContent, /Companion will keep/);
});

test('previewing a snapshot preserves an existing album opt-out', async () => {
    const { field, calls } = catalogFixture({ id: 'album', title: 'Current', revision: 'v2', path: 'Folder',
        year: 2005, protectAlbumEdits: false, snapshots: [{ title: 'First', year: 2001, utc: '2026-01-02' }] });
    field('Kind').value = 'album';
    field('Kind').handlers.change();
    field('Query').value = 'Current';
    await field('Search').click();
    field('Results').children[0].click();
    assert.equal(field('ProtectAlbumEdits').checked, false);
    field('Versions').value = '0';
    field('Versions').handlers.change();
    await field('Save').click();
    assert.equal(JSON.parse(calls[1].body).protectAlbumEdits, false);
    assert.equal(JSON.parse(calls[1].body).title, 'First');
});

test('changing catalog type cancels stale search results and invalidates the previous selection', async () => {
    const { field, calls } = catalogFixture();
    field('Query').value = 'Example';
    const pending = field('Search').click();
    field('Kind').value = 'album';
    field('Kind').handlers.change();
    await pending;
    assert.equal(field('Results').children.length, 0);
    assert.equal(field('Query').value, 'Example');
    await field('Search').click();
    field('Results').children[0].click();
    field('Kind').value = 'track';
    field('Kind').handlers.change();
    assert.equal(field('TrackField').hidden, false);
    assert.equal(field('Protection').hidden, true);
    assert.equal(field('ProtectAlbumEdits').disabled, true);
    assert.equal(field('Track').disabled, false);
    assert.equal(field('Fields').hidden, true);
    await field('Save').click();
    assert.equal(calls.length, 2);
    await field('Search').click();
    assert.deepEqual(calls[2].query, { projectionId: 'music', query: 'Example' });
});

const liveScript = await readFile(new URL('../Configuration/album-live.js', import.meta.url), 'utf8');

function liveAlbum() {
    const id = 'a'.repeat(32);
    const item = { Id: id, Type: 'MusicAlbum', Name: 'First', RunTimeTicks: 10 };
    const listeners = {};
    const events = [];
    const api = { getCurrentUserId: () => 'user', getItem: async () => ({ ...item }) };
    const doc = { addEventListener: (key, fn) => { listeners[key] = fn; }, querySelector: () => null };
    const page = { id: 'itemDetailPage', isConnected: true, getClientRects: () => [{}],
        dispatchEvent(event) { events.push(event.type); listeners[event.type]({ target: page }); } };
    const context = {
        window: { ApiClient: api }, document: doc, location: { hash: '#/details?id=' + id }, URLSearchParams,
        setInterval(fn) { listeners.tick = fn; return 1; }, clearInterval() { delete listeners.tick; },
        clearTimeout, setTimeout, CustomEvent: class { constructor(type) { this.type = type; } }
    };
    vm.runInNewContext(liveScript, context);
    listeners.viewshow({ target: page });
    return { item, events, listeners, doc, page };
}

test('open albums repaint on metadata and duration changes without repeated renders', async () => {
    const { item, events, listeners, page } = liveAlbum();
    await new Promise(resolve => setImmediate(resolve));
    await listeners.tick();
    assert.deepEqual(events, []);
    item.RunTimeTicks = 20;
    await listeners.tick();
    await listeners.tick();
    assert.deepEqual(events, ['viewbeforehide', 'viewshow']);
    item.Name = 'Edited';
    await listeners.tick();
    assert.equal(events.length, 4);
    listeners.viewbeforehide({ target: page });
    assert.equal(listeners.tick, undefined);
});

test('open albums defer updates while editing or hidden and stop on non-album navigation', async () => {
    const { item, events, listeners, doc } = liveAlbum();
    await new Promise(resolve => setImmediate(resolve));
    item.ProductionYear = 2024;
    doc.hidden = true;
    await listeners.tick();
    doc.hidden = false;
    doc.querySelector = () => ({});
    await listeners.tick();
    assert.deepEqual(events, []);
    doc.querySelector = () => null;
    await listeners.tick();
    assert.equal(events.length, 2);
    item.Type = 'Movie';
    await listeners.tick();
    assert.equal(listeners.tick, undefined);
});

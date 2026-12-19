import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import test from 'node:test';
import vm from 'node:vm';

const html = await readFile(new URL('../../Configuration/configPage.html', import.meta.url), 'utf8');

function fixture(names, globals) {
    const fields = new Map();
    const context = vm.createContext({
        document: { querySelector(selector) {
            if (!fields.has(selector)) fields.set(selector, { replaceChildren() {} });
            return fields.get(selector);
        } },
        ...globals
    });
    for (const name of names) {
        const source = html.match(new RegExp(
            '^            (?:async )?function ' + name + '\\([^\\n]*\\n[\\s\\S]*?^            }', 'm'))?.[0];
        assert.ok(source, name);
        vm.runInContext(source, context);
    }
    return { context, field: selector => context.document.querySelector(selector) };
}

test('choosing a cloud folder leaves the migration profile disabled', () => {
    const f = fixture(['currentCloudBrowserListing', 'useCloudFolder'], {
        CloudActiveProfileId: 'staged',
        CloudBrowserListing: { profileId: 'staged', remote: 'backup', path: 'Music' },
        normalizeCloudPath: path => path
    });
    f.field('#CloudRemoteName').value = 'backup';
    f.field('#CloudBrowserPath').value = 'Music';
    f.field('#CloudProjectionEnabled').checked = false;
    f.context.useCloudFolder();
    assert.equal(f.field('#CloudRemotePath').value, 'Music');
    assert.equal(f.field('#CloudProjectionEnabled').checked, false);
    assert.match(f.field('#CloudBrowserStatus').textContent, /keep the profile disabled/);

    f.field('#CloudBrowserPath').value = 'Unverified';
    f.context.useCloudFolder();
    assert.equal(f.field('#CloudRemotePath').value, 'Music');
});

test('a late folder listing cannot overwrite the current profile', async () => {
    let resolve;
    const f = fixture(['clearCloudBrowserListing', 'browseCloud'], {
        CloudActiveProfileId: 'first', CloudBrowserRequest: 0,
        normalizeCloudPath: path => path,
        ApiClient: { getUrl: path => path, getJSON: () => new Promise(done => { resolve = done; }) },
        renderCloudEntries: () => assert.fail('stale entries were rendered')
    });
    const pending = f.context.browseCloud('backup', 'Music');
    assert.equal(f.field('#CloudUseFolderButton').disabled, true);
    f.context.CloudActiveProfileId = 'second';
    resolve({ remote: 'backup', path: 'Music', entries: [] });
    assert.equal(await pending, null);
    assert.equal(f.field('#CloudUseFolderButton').disabled, true);
});

const candidate = { profileId: 'music', libraryName: 'Music' };
const emptyListing = { remote: 'backup', path: 'Music', entries: [], truncated: false };

function migrationFixture(getListing) {
    const submitted = [];
    const f = fixture(['startMigration', 'migrationFailureGuidance'], {
        CloudMigrationCandidatesRequest: 1,
        migrationDirection: () => 'local-to-vfs',
        normalizeCloudPath: path => path,
        AudioGatewayConfig: { pluginUniqueId: 'plugin' },
        ApiClient: {
            getPluginConfiguration: async () => ({ CloudLibraries: [
                { Id: 'music', RemoteName: 'backup', RemotePath: 'Music' }
            ] }),
            getUrl: path => path,
            getJSON: getListing,
            ajax: async options => submitted.push(JSON.parse(options.data))
        },
        refreshMigrations: async () => {},
        migrationErrorCode: async () => null
    });
    return { ...f, submitted };
}

test('only an observed, complete empty listing reaches migration admission', async () => {
    for (const listing of [
        null,
        { ...emptyListing, entries: null },
        { ...emptyListing, truncated: undefined },
        { ...emptyListing, truncated: true },
        { ...emptyListing, path: 'Other folder' },
        { ...emptyListing, remote: 'other' },
        { ...emptyListing, entries: [{ name: 'Existing.flac' }] }
    ]) {
        const f = migrationFixture(async () => listing);
        await f.context.startMigration(candidate, 'local-to-vfs', 1);
        assert.equal(f.submitted.length, 0);
    }
    const f = migrationFixture(async () => emptyListing);
    await f.context.startMigration(candidate, 'local-to-vfs', 1);
    assert.deepEqual(f.submitted, [{ ...candidate, direction: 'local-to-vfs' }]);
});

test('switching migration views while browsing prevents a stale prepare request', async () => {
    const f = migrationFixture(async () => {
        f.context.CloudMigrationCandidatesRequest++;
        return emptyListing;
    });
    await f.context.startMigration(candidate, 'local-to-vfs', 1);
    assert.equal(f.submitted.length, 0);
});

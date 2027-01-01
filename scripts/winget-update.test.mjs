import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { prepare, skipReason, submit } from './winget-update.mjs';

const release = { tagName: 'v0.4.10', isDraft: false, isPrerelease: false, publishedAt: '2027-01-01T14:00:00Z' };
const catalog = {
  repository: { object: { entries: [{ name: '0.4.9' }] } },
  search: { nodes: [] },
};

test('waits for first admission and skips existing or superseded versions and matching open PRs', () => {
  assert.match(skipReason('0.4.10', { ...catalog, repository: { object: null } }), /tag=v0\.4\.10 and dry_run=false/);
  for (const version of ['0.4.8', '0.4.9']) assert.match(skipReason(version, catalog), /already contains/);
  const pr = { url: 'https://github.com/microsoft/winget-pkgs/pull/123',
    files: { nodes: [{ path: 'manifests/s/shenxianovo/OrchardScreen/0.4.10/shenxianovo.OrchardScreen.yaml' }] } };
  const pending = { ...catalog, search: { nodes: [pr] } };
  assert.match(skipReason('0.4.10', pending), /pull\/123/);
  assert.equal(skipReason('0.4.11', pending), undefined);
});

test('rejects drafts, prereleases, invalid tags and release mismatches before downloading', () => {
  for (const tag of ['v1.0.0-rc.1', 'main', '0.4.10', 'v1.0.0\nextra']) {
    assert.throws(() => prepare(tag, '', () => assert.fail()), /stable tag/);
  }
  for (const patch of [{ isDraft: true }, { isPrerelease: true }, { tagName: 'v0.4.9' }]) {
    assert.throws(() => prepare(release.tagName, '', () => JSON.stringify({ ...release, ...patch })), /published stable/);
  }
});

test('checks both downloads before preparing a new version with the tagged installer AppId and UTC date', t => {
  const dir = mkdtempSync(join(tmpdir(), 'winget-update-'));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  const guid = '12345678-1234-1234-1234-123456789ABC';
  const sums = ['x64', 'arm64'].map(arch => {
    const filename = `OrchardScreen-v0.4.10-win-${arch}-setup.exe`;
    writeFileSync(join(dir, filename), arch);
    return `${createHash('sha256').update(arch).digest('hex')}  ${filename}`;
  });
  writeFileSync(join(dir, 'SHA256SUMS.txt'), sums.join('\r\n'));
  function run(command, arg) {
    if (command === 'release' && arg === 'view') return JSON.stringify(release);
    if (command === 'release' && arg === 'download') return;
    if (arg === 'graphql') return JSON.stringify({ data: catalog });
    assert.match(arg, /OrchardScreen\.iss\?ref=v0\.4\.10$/);
    return `AppId={{${guid}}`;
  }
  for (const arch of ['x64', 'arm64']) {
    const path = join(dir, `OrchardScreen-v0.4.10-win-${arch}-setup.exe`);
    writeFileSync(path, 'corrupted');
    assert.throws(() => prepare(release.tagName, dir, run), new RegExp('SHA-256 mismatch.*' + arch));
    writeFileSync(path, arch);
  }
  assert.equal(prepare(release.tagName, dir, run), undefined);
  const yaml = readFileSync(join(dir, 'manifests', 'shenxianovo.OrchardScreen.installer.yaml'), 'utf8');
  assert.ok(yaml.includes(`ProductCode: '{${guid}}_is1'`));
  assert.match(yaml, /^ReleaseDate: '2027-01-01'$/m);
});

test('submits exactly three files from the shared base and resumes an interrupted submission without overwriting branches', t => {
  const dir = mkdtempSync(join(tmpdir(), 'winget-submit-'));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  mkdirSync(join(dir, 'manifests'));
  const names = ['installer.yaml', 'locale.en-US.yaml', 'yaml'].map(suffix => 'shenxianovo.OrchardScreen.' + suffix);
  for (const name of names) writeFileSync(join(dir, 'manifests', name), name);
  const upstream = 'repos/microsoft/winget-pkgs';
  const fork = 'repos/shenxianovo/winget-pkgs';
  const refs = [];
  const url = 'https://github.com/microsoft/winget-pkgs/pull/123';
  let tree = 'new-tree', attempts = 0;
  function request(path, body) {
    switch (path) {
      case upstream + '/compare/master...shenxianovo:master':
        return { merge_base_commit: { sha: 'base', commit: { tree: { sha: 'base-tree' } } } };
      case fork + '/git/trees':
        assert.equal(body.base_tree, 'base-tree');
        assert.deepEqual(body.tree.map(file => file.path),
          names.map(name => 'manifests/s/shenxianovo/OrchardScreen/0.4.10/' + name));
        assert.deepEqual(body.tree.map(file => file.content), names);
        return { sha: 'new-tree' };
      case fork + '/git/matching-refs/heads/orchardscreen-v0.4.10':
        return refs;
      case fork + '/git/commits':
        assert.deepEqual(body.parents, ['base']);
        assert.equal(body.tree, 'new-tree');
        return { sha: 'new-commit' };
      case fork + '/git/refs':
        assert.deepEqual(body, { ref: 'refs/heads/orchardscreen-v0.4.10', sha: 'new-commit' });
        refs.push({ ref: body.ref, object: { sha: body.sha } });
        return;
      case fork + '/git/commits/new-commit':
        return { tree: { sha: tree }, parents: [{ sha: 'base' }] };
      case upstream + '/pulls':
        assert.equal(body.head, 'shenxianovo:orchardscreen-v0.4.10');
        assert.equal(body.base, 'master');
        return ++attempts === 1 ? {} : { html_url: url };
      default:
        assert.fail('Unexpected request to ' + path);
    }
  }
  assert.throws(() => submit(release.tagName, dir, request), /pull request URL/);
  assert.equal(submit(release.tagName, dir, request), url);
  assert.equal(refs.length, 1);
  tree = 'manual-edit';
  assert.throws(() => submit(release.tagName, dir, request), /other changes/);
  assert.equal(attempts, 2);
});

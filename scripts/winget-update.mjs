import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { appendFileSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';
import { renderManifests } from './render-winget-manifests.mjs';

const repo = 'shenxianovo/OrchardScreen';
const fork = 'repos/shenxianovo/winget-pkgs';
const upstream = 'repos/microsoft/winget-pkgs';
const folder = 'manifests/s/shenxianovo/OrchardScreen';
const query = `{
  repository(owner: "microsoft", name: "winget-pkgs") {
    object(expression: "master:${folder}") { ... on Tree { entries { name } } }
  }
  search(type: ISSUE, query: "repo:microsoft/winget-pkgs is:pr is:open in:title shenxianovo.OrchardScreen", first: 20) {
    nodes { ... on PullRequest { url files(first: 10) { nodes { path } } } }
  }
}`;

export function skipReason(version, { repository, search }) {
  const path = `${folder}/${version}/`;
  const open = search.nodes.find(pr => pr.files.nodes.some(file => file.path.startsWith(path)));
  if (open) return `Already submitted in ${open.url}`;
  if (!repository.object) return `Waiting for the first WinGet PR. After it merges, run with tag=v${version} and dry_run=false.`;
  const existing = repository.object.entries.find(({ name }) =>
    /^\d+\.\d+\.\d+$/.test(name) && name.localeCompare(version, 'en', { numeric: true }) >= 0);
  if (existing) return `WinGet already contains ${existing.name}.`;
}

function gh(...args) {
  return execFileSync('gh', args, { encoding: 'utf8' });
}

function stableVersion(tag) {
  if (!/^v\d+\.\d+\.\d+$/.test(tag)) throw new Error('Expected a stable tag (vX.Y.Z).');
  return tag.slice(1);
}

export function prepare(tag, dir, run = gh) {
  const version = stableVersion(tag);
  const release = JSON.parse(run('release', 'view', tag, '--repo', repo,
    '--json', 'tagName,isDraft,isPrerelease,publishedAt'));
  if (release.tagName !== tag || release.isDraft || release.isPrerelease) {
    throw new Error(`${tag} is not a published stable release.`);
  }

  const installers = ['x64', 'arm64'].map(arch => `OrchardScreen-${tag}-win-${arch}-setup.exe`);
  run('release', 'download', tag, '--repo', repo, '--dir', dir, '--pattern', 'SHA256SUMS.txt',
    ...installers.flatMap(file => ['--pattern', file]));
  const sums = readFileSync(join(dir, 'SHA256SUMS.txt'), 'utf8');
  for (const file of installers) {
    const digest = createHash('sha256').update(readFileSync(join(dir, file))).digest('hex');
    if (!sums.split(/\r?\n/).includes(`${digest}  ${file}`)) throw new Error(`SHA-256 mismatch for ${file}`);
  }
  // Use the AppId shipped with this version even on a later manual dispatch.
  const iss = run('api', `repos/${repo}/contents/packaging/windows/OrchardScreen.iss?ref=${tag}`,
    '-H', 'Accept: application/vnd.github.raw+json');
  const manifests = renderManifests({ version, sums, iss, releaseDate: release.publishedAt.slice(0, 10) });
  const out = join(dir, 'manifests');
  mkdirSync(out);
  for (const [filename, yaml] of Object.entries(manifests)) writeFileSync(join(out, filename), yaml);
  console.log(`Verified both installers and rendered WinGet manifests for ${tag}.`);
  return skipReason(version, JSON.parse(run('api', 'graphql', '-f', `query=${query}`)).data);
}

function api(path, body) {
  const args = body ? ['--method', 'POST', '--input', '-'] : [];
  return JSON.parse(execFileSync('gh', ['api', path, ...args], { input: JSON.stringify(body), encoding: 'utf8' }));
}

export function submit(tag, dir, request = api) {
  const version = stableVersion(tag);
  const title = `New version: shenxianovo.OrchardScreen version ${version}`;
  const files = ['installer.yaml', 'locale.en-US.yaml', 'yaml'].map(suffix => {
    const name = `shenxianovo.OrchardScreen.${suffix}`;
    const content = readFileSync(join(dir, 'manifests', name), 'utf8');
    return { path: `${folder}/${version}/${name}`, type: 'blob', mode: '100644', content };
  });

  // Start from the common ancestor. Syncing the whole fork can require the PAT
  // to have workflow write access when upstream changes its Actions files.
  const base = request(`${upstream}/compare/master...shenxianovo:master`).merge_base_commit;
  const tree = request(`${fork}/git/trees`, { base_tree: base.commit.tree.sha, tree: files });
  const branch = `orchardscreen-${tag}`;
  const ref = `refs/heads/${branch}`;
  const existing = request(`${fork}/git/matching-refs/heads/${branch}`).find(item => item.ref === ref);
  if (existing) {
    // A previous run may have pushed the branch but failed to open the PR.
    const commit = request(`${fork}/git/commits/${existing.object.sha}`);
    if (commit.tree.sha !== tree.sha || commit.parents.length !== 1 || commit.parents[0].sha !== base.sha) {
      throw new Error(`Branch ${branch} has other changes. Check it before resubmitting.`);
    }
  } else {
    const commit = request(`${fork}/git/commits`, { message: `build(winget): update shenxianovo.OrchardScreen to ${version}`, tree: tree.sha, parents: [base.sha] });
    request(`${fork}/git/refs`, { ref, sha: commit.sha });
  }
  const pr = request(`${upstream}/pulls`, {
    title, head: `shenxianovo:${branch}`, base: 'master',
    body: `Update [OrchardScreen ${tag}](https://github.com/${repo}/releases/tag/${tag}).\n\n` +
      'Verified the x64 and arm64 installers against SHA256SUMS.txt and ran `winget validate`.',
  });
  if (!pr.html_url) throw new Error('GitHub did not return a WinGet pull request URL.');
  return pr.html_url;
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const [, , command, tag] = process.argv;
  if (command === 'prepare') {
    const reason = prepare(tag, process.env.RUNNER_TEMP);
    if (reason) console.log(`::notice::${reason}`);
    appendFileSync(process.env.GITHUB_OUTPUT, `submit=${!reason}\n`);
  } else if (command === 'submit') {
    if (!process.env.GH_TOKEN) throw new Error('Set WINGET_TOKEN in the winget environment.');
    const url = submit(tag, process.env.RUNNER_TEMP);
    console.log(url);
    appendFileSync(process.env.GITHUB_STEP_SUMMARY, `WinGet PR for ${tag}: ${url}\n`);
  } else throw new Error('Expected prepare or submit.');
}

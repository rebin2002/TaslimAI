import test from 'node:test';
import assert from 'node:assert/strict';
import { classify, select } from './web-release-scope.mjs';

const component = 'apps/web/src/components/';
const change = 'M\0' + component + 'FullMovieWorkspaceView.tsx\0';
test('limited UI changes and co-located tests', () => {
  for (const name of ['MovieDirectorPanel.tsx', 'movie/VideoEditor.module.css', 'StudioChooser.test.tsx', 'VoiceStudioView.tsx']) {
    assert.equal(classify(change + 'A\0' + component + name + '\0'), 'web');
  }
});
test('mixed, sensitive, unknown and oversized changes stay full', () => {
  for (const path of ['apps/api/App.cs', 'apps/web/src/app/api/[...path]/route.ts', 'apps/web/package.json',
    'apps/web/src/lib/movie.ts', 'apps/web/e2e/movie-v2.spec.ts', '.github/workflows/ci.yml',
    component + 'MovieQuote.tsx', component + 'MovieAuth.tsx', component + 'Other.tsx']) {
    assert.equal(classify(change + 'M\0' + path + '\0'), 'full', path);
  }
  for (const diff of ['', change.repeat(13), change.slice(0,-1), 'D' + change.slice(1), 'T' + change.slice(1)]) {
    assert.equal(classify(diff), 'full');
  }
});
test('only verified same-repository main PRs qualify', () => {
  const repo = { full_name: 'example/project' };
  const pr = { base: { ref: 'main', sha: 'a' }, head: { repo, sha: 'b' } };
  const run = (overrides = {}, event = 'pull_request', parents = 'a b') =>
    select(event, { repository: repo, pull_request: { ...pr, ...overrides } }, cmd => cmd === 'show' ? parents : change);
  assert.equal(run(), 'web');
  assert.equal(run({}, 'push'), 'full');
  assert.equal(run({}, 'pull_request', 'a c'), 'full');
  assert.equal(run({ labels: [{ name: 'full-ci' }] }), 'full');
  assert.equal(run({ base: { ref: 'release' } }), 'full');
  assert.equal(run({ head: { repo: { full_name: 'fork' }, sha: 'b' } }), 'full');
});

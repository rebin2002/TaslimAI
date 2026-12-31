import { execFileSync } from 'node:child_process';
import { appendFileSync, readFileSync } from 'node:fs';
import { pathToFileURL } from 'node:url';

const ui = /^apps\/web\/src\/components\/(?:(?:movie\/)?(?:Movie|FullMovie|QuickMovie|DirectorProposal)[A-Za-z0-9]*|movie\/VideoEditor|(?:Image|Music|Voice|Social)StudioView|StudioChooser|HomeStudios|AssetLibrary)(?:\.test\.tsx?|\.tsx|\.module\.css)$/;
const sensitive = /auth|billing|payment|checkout|price|pricing|credit|cost|quote|permission|session|admin|token|private|security|upload|provider|account|wallet|subscription/i;

export function classify(diff) {
  const fields = diff.split('\0');
  if (fields.pop() !== '' || !fields.length || fields.length % 2 || fields.length > 24) return 'full';
  for (let i = 0; i < fields.length; i += 2) {
    const file = fields[i + 1];
    if (!['M', 'A'].includes(fields[i]) || !ui.test(file) || sensitive.test(file)) return 'full';
  }
  return 'web';
}

export function select(eventName, event, git) {
  const pr = event.pull_request;
  if (eventName !== 'pull_request' || pr?.base?.ref !== 'main' ||
      !pr.head?.repo?.full_name || pr.head.repo.full_name !== event.repository?.full_name ||
      pr.labels?.some(label => label.name.toLowerCase() === 'full-ci')) return 'full';
  const parents = git('show', '-s', '--format=%P', 'HEAD').trim();
  if (parents !== pr.base.sha + ' ' + pr.head.sha) return 'full';
  return classify(git('diff', '--name-status', '--no-renames', '-z', 'HEAD^1', 'HEAD', '--'));
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  let lane = 'full';
  try {
    lane = select(process.env.GITHUB_EVENT_NAME, JSON.parse(readFileSync(process.env.GITHUB_EVENT_PATH)),
      (...args) => execFileSync('git', args, { encoding: 'utf8' }));
  } catch {
    console.warn('Unable to verify PR scope. Running full checks.');
  }
  console.log('Release checks: ' + lane);
  appendFileSync(process.env.GITHUB_OUTPUT, 'lane=' + lane + '\n');
  appendFileSync(process.env.GITHUB_STEP_SUMMARY, 'Release checks: **' + lane + '**\n');
}

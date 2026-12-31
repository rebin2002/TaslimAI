# Web release checks

Small same-repository pull requests into main automatically use focused checks when every change matches the component list in scripts/web-release-scope.mjs. This covers selected Movie, Image, Voice, Music, Social, studio chooser and asset UI files, CSS modules and co-located tests. The limit is 12 added or modified files. Paths are a routing signal, so reviewers should request full checks for sensitive logic inside an otherwise eligible component.

For major releases or higher-risk changes, apply the full-ci label before pushing the next commit. Adding the label alone does not start a run. Check the **Select release checks** job summary on the new commit. Unknown paths, API and proxy changes, shared libraries, workflow edits, deletions and unverified diffs default to full checks.

The web path retains the dependency audit, frontend tests, lint, type check, production build, focused Playwright coverage against the local API, smoke contracts and existing independent gates. The full API suite, PDF acceptance, remaining browser tests and production cache checks run on main and full PRs. Main checks happen after merge and may overlap deployment. Existing merge requirements and deployment triggers are unchanged.

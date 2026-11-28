Run the active REOS sprint to completion by following the `start-sprint` skill (`.claude/skills/start-sprint/SKILL.md`). Read CLAUDE.md, docs/DECISIONS.md and docs/QUESTIONS.md first.

Never hardcode a sprint number: work whatever sprint is Active in Jira (`project = REOS AND sprint in openSprints()`), so this same command works for every sprint. Do not start or close a sprint in Jira unless the owner says so in words.

In short: probe and claim; classify the stories (build, human, decision; schema or not); fan out one remote session per independent story (at most two schema sessions, each with its upgrade number); merge finished branches serially, regenerating migrations once after any schema merge; run `tools/regress.sh`; push `main` and `Team` together (`git push origin Team:main Team:Team`) only when it prints REGRESSION GREEN; move stories In Progress, then In Review, and Done only on the owner's sign-off; update the docs; run the exit checks.

Human and decision stories never block the loop. Every judgement call goes in docs/QUESTIONS.md as "Built to ..., say if wrong". Never push failing tests, never skip a test to get green, never commit a file with conflict markers.

Stop only on `<<<RELEASEOS_SPRINT_DONE>>>` (exit checks pass) or `<<<RELEASEOS_SPRINT_STALLED: one-line reason>>>` (a technical error you cannot resolve after genuinely trying).

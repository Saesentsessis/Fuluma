# Testing the Claude skills

How the two diagnosis skills were tested (2026-11-23/24) and how to test them again after a change.

| Skill | Where | Audience |
|---|---|---|
| `fuluma-render-debug` | `plugins/fuluma/skills/` (Claude Code plugin; marketplace in `.claude-plugin/marketplace.json`) | package users |
| `fuluma-dev-render-debug` | `.claude/skills/` (found by Claude Code in this repository) | package development |

## Test cases

Each skill keeps its cases in `evals/<case>/`, in the format of Anthropic's skill-creator (which `claude plugin eval` also reads):

- `prompt.md`: a settings block (`allowed_tools: [Read, Glob, Grep, Bash]`, turn and time limits), then the user's message as a user would write it.
- `case.yaml`: name and `expected_outcome` (the planted cause and the reply we want).
- `graders/NN-*.md`: one assertion per file (`type: llm`). Word them about the reply ("Names X as the cause", "Asks before changing anything"), never about where it is saved.
- `files/` + `place-files.sh`: a small faulty project (YAML assets, scene, scripts, logs) copied into the run's working folder. Each case plants **one** fault that a careful reader can find from the files alone. The rest of the chain must be correct, or the case tests two things.

The user skill's cases may only rely on what ships in the package and the plugin. The dev skill's cases may point at anything in the repository (`docs/dev`, tests, scripts).

## Running

1. Create a workspace **outside the repository** (the session scratchpad): `<skill>-iteration-<N>-<model>/<case>/{with_skill,without_skill}/`. Copy each case's `files/` into each run's `project/` folder. Write `eval_metadata.json` (`eval_name`, `prompt`, `assertions`) next to the two configurations.
2. Start one subagent per case × configuration × model, in one go: **with the skill** (the prompt names the `SKILL.md` path) and **without** (same prompt, no skill). Use the models the skill must work on: Sonnet and Haiku so far. Each prompt says:
   - work read-only: change no project files, run neither Unity nor the phones;
   - save the reply to `outputs/report.md`; if that write is refused, return the whole reply as the final message.
3. Record `total_tokens` and `duration_ms` from each agent's completion notification into the run's `timing.json`. The notification is the only place they appear.

Limits and pitfalls:
- At most 20 subagents run at once; queue the rest.
- Subagents are often refused `Write`. Save their returned text as `report.md` yourself, marked "Saved by the eval runner". Their `.output` files are empty, so copy the text while it's in the conversation. After a context compaction, recover it from the session transcript (`~/.claude/projects/<project>/<session>.jsonl`, `<agent-message from="<id>">`).
- Keep an `agent id → run directory` list in the workspace while the runs are going.

## Grading and review

1. Grade every run against its assertions into `grading.json` (`expectations[]` with `text`, `passed`, `evidence`, plus a `summary`). Write the grading rule for judgment calls down once and apply it to every run. Example: "asks first" passes only if the reply ends with a question and claims no change.
2. Aggregate each workspace from the skill-creator folder: `python -m scripts.aggregate_benchmark <workspace> --skill-name <name>`. Add your own observations to `notes` in `benchmark.json`, for example non-discriminating assertions or time and token differences.
3. Build the viewer: `python eval-viewer/generate_review.py <workspace> --skill-name <name> --benchmark <workspace>/benchmark.json --static <file>.html` (add `--previous-workspace` when the cases are the same as last time). Send the file to the user. Their feedback comes back as `feedback.json`.

## Reading the results

- A case is useful only if it **discriminates**: if the baseline also passes, it doesn't show what the skill adds. Round 1 (three cases per skill) gave 100% with the skill and 87-100% without. So round 2 used harder faults: Custom stripping, a Keep box off the beam, statics with domain reload off, Editor Only sync, MSAA with the light buffer, Adreno clip cost, and a new shader keyword.
- Results so far:
  - User skill: 100% with it, 87% without, on both models. Baselines find the causes but often hand over a fix without asking, and the Haiku baseline hedged on stripped variants.
  - Dev skill: 100% with it, and 100% (Sonnet) or 90% (Haiku) without. Its cases are still too easy for a baseline that can read `docs/dev`.
  - Round 3 (2026-11-30, after the skills were updated for 0.2.0 and 0.3.0): user skill on `gles-phones-dark-from-android-override` (new), `build-glare-from-custom-stripping` and `android-renderer-without-feature`; dev skill on `new-keyword-breaks-schema-test`. Both configurations could read the 0.3.0 package source as the user's installed package.

    | Skill | Model | With skill | Without |
    |---|---|---|---|
    | User | Sonnet | 15/15 | 11/15 |
    | User | Haiku | 15/15 | 11/15 |
    | Dev | Sonnet | 5/5 | 4/5 |
    | Dev | Haiku | 4/5, then 5/5 twice | 4/5 |

    Every baseline found every planted cause. The skills' gain is asking before changing anything (no baseline asked) and, in the Android case, ruling out the GPU and graphics API from the logcat. The new OpenGL ES case doesn't discriminate on the diagnosis (the build log's buffer-type warning names the cause), but it checks that the skill leads to the right fix: every run kept the constant-buffer variants, none offered Prefer Structured. Haiku with the dev skill ended on verification steps instead of asking; after the Report section was made explicit (end with the question, also for "what do I need to change"), both reruns asked. With the skill a run costs about 17-33k more tokens.
  - Round 4 (2026-12-04, after the user skill was rewritten for 0.4.0): user skill on all 10 cases, including the new
    `profiles-off-after-upgrade`, **Sonnet only, at low effort** (subagents with `effort: low`; the Haiku wave was
    dropped to save usage limits). Each run read a scratch copy of the package (0.4.0, or 0.3.1 for
    `build-glare-from-custom-stripping`, whose Lamp Glare keyword group exists only up to 0.3.x), so no run could read
    this repository's docs or evals. Each subagent got a one-line prompt pointing at its `task.md` (the round 3 prompt
    text, per run).

    | Skill | Model | With skill | Without |
    |---|---|---|---|
    | User | Sonnet (low effort) | 49/49 | 36/49 |

    Again every baseline found every planted cause, the new case included (from the package CHANGELOG). The skill's gain:
    asking before changing anything (9 of 10 baselines didn't), using the logcat to rule out the GPU (Android case), and
    the right event value (the sky baseline proposed 350, which is Before Rendering Skybox and would not fix it). With
    the skill, runs read the package version first and named a pre-0.4.0 `fidelityFeatures` (65543) as a side finding,
    each time marked unrelated. Cost: about +15k tokens and +4 s per run. Haiku remains unmeasured for 0.4.0.
- The aggregation script expects `eval-<n>/<config>/run-1/grading.json`; with the flat `<case>/<config>/` layout,
  stage a copy in that shape (`_bench/`) and aggregate that.
- **Cases go stale with the code.** Check each case's expected answer against the repository before rerunning: round 3 found `new-keyword-breaks-schema-test` still expecting 1440 → 2880 spot light variants, which the GPU buffer type group had made 4320 → 8640.
- When the skill changes, rerun the affected cases on both models. Compare them with the previous iteration in the viewer. Add a case for every real misdiagnosis that turns up.

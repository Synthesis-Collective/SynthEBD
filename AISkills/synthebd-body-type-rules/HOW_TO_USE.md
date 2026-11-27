# Using an AI assistant to build or refine body type rules

SynthEBD can label every BodySlide preset with body-shape descriptors (Build, Waist, BustSize and so on), so
that asset packs and BodyGen configs give each NPC textures and bodies that suit their shape. The labels come
from a **body type rule file**: measurements of each preset's body plus rules over those numbers.

Building a rule file is slow, careful work: you decide what each label means and judge many bodies by eye,
and the rules have to agree with you. An AI assistant can do the bookkeeping and the number work:
- drafting rules from your descriptions;
- building review lists;
- checking your judgements against the rules;
- proposing changes and showing what each one would change;
- keeping every edit safe.

This folder teaches it how.

## What you need

1. **SynthEBD** with `SynthEBD.CLI.exe` beside `SynthEBD.exe`, on a PC with Skyrim SE/AE.
2. **An AI assistant that runs on your PC** with access to your files and the ability to run programs, such
   as **Claude Code** (terminal, or its VS Code / JetBrains extension), Codex CLI or Gemini CLI. A cloud chat
   (claude.ai in a browser, or the chat tab of a desktop app) can't see your files or run SynthEBD's tools.
3. **Python 3** (any recent version; nothing extra to install).
4. **A "Zeroed Sliders" build of your body.** In BodySlide, build the body with every slider at 0 and with
   *Build Morphs* ticked, and make sure that build wins in your mod manager. The rule file's points and
   regions are defined on that body.
5. **Your BodySlide presets installed.** The rules are fitted to the presets you have; more variety gives
   better rules.

## Scenario 1: Refine a category you already have

> Read `C:\Games\SynthEBD\AISkills\synthebd-body-type-rules\SynthEBD_SKILL.md` and follow it.
> My CBBE 3BA rules call too many bodies "Curvy". Help me fix the Build: Curvy rule.
> SynthEBD is at `C:\Games\SynthEBD`; use `C:\temp\RulesWork` as the work folder.

The assistant will:
1. ask how you tell "Curvy" by eye;
2. write a short review list of bodies for you to judge in the Annotation Panel;
3. go through every body where your call and the rules disagree;
4. propose a change, showing how many bodies it moves.

It changes nothing until you say "apply it", and only while SynthEBD is closed.

## Scenario 2: Add a new category

> Read `…\SynthEBD_SKILL.md` and follow it. I want a new "Shoulders" category with values Narrow, Average and
> Broad for my CBBE 3BA rules.

Expect questions about what each value means to you, and about which points on the body show it. You place
any new points or regions in SynthEBD's Auto-Annotation editor; the assistant suggests where. After a scan
(Match Presets), it drafts rules, and you review them in a few rounds.

## Scenario 3: Start a rule file for a new body type

> Read `…\SynthEBD_SKILL.md` and follow it. I want to build a body type rule file for BHUNP from scratch.

This is a long project: the reference CBBE 3BA file took months. The assistant works one category at a time,
measured categories first and combined ones (like Build) last, and keeps a record of what you have approved.

## Scenario 4: Clean up a rule file before sharing it

> Read `…\SynthEBD_SKILL.md` and follow it. Do the QC pass on my CBBE 3BA rule file before I share it.

It checks names (plain English, Left and Right on the NPC's own side), switches off unused measurements,
removes dead rule branches, and checks that no body's labels change.

## Good to know

- **Close SynthEBD before the assistant writes the rule file.** SynthEBD saves its own copy when it closes and
  would undo the edit. The assistant checks this, and backs the file up before every change (as
  `….pre-<step>.bak`, beside the file).
- **You approve; it doesn't.** Statuses and approvals are yours. It records them so it can warn you when an
  approved category changes later.
- Your judgements are the reference, but everyone's eye wanders. When it asks you to re-look at a body, that
  isn't doubting you: it is how the rules end up matching what you actually see.
- If you'd like some presets left off your review lists, give it the words to skip in their names.
- Claude Code users can install this as a personal skill: copy the `synthebd-body-type-rules` folder into
  `%USERPROFILE%\.claude\skills\` and rename `SynthEBD_SKILL.md` to `SKILL.md` inside it.

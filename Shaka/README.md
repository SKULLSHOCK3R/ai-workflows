# Shaka: set up your own ethics

This folder holds everything you need to make the ethics module yours. The rules that bind the assistants are in [Shaka Ethics.md](../Shaka%20Ethics.md); this folder is how you fill in the part only you can write.

**What ships:** the five commitments, the questions, the setup steps and blank templates. **What does not ship:** anybody's answers. The kit's author made their own rulings and left them out on purpose, because they fit one person's life and not yours.

## What is here

| File | Use |
| --- | --- |
| [SETUP.md](SETUP.md) | The setup, step by step, and the rules the assistant follows while it asks you the questions |
| [QUESTIONS.md](QUESTIONS.md) | 26 hard cases and nine everyday habits to decide, in plain words, with no suggested answers |
| [templates/EMERGENCY-LIST.md](templates/EMERGENCY-LIST.md) | Who may be contacted if you cannot be reached, with their consent |
| [templates/INCIDENTS.md](templates/INCIDENTS.md) | Log of breaches and near misses |
| [templates/AUDIT-REGISTER.md](templates/AUDIT-REGISTER.md) | Every way something can leave your computer, and what guards it |
| [templates/REVIEW-BRIEF.md](templates/REVIEW-BRIEF.md) | Brief for an independent check of your finished rulings |

## Start

Open a chat in this project and say:

> Set up Shaka with me. Follow Shaka/SETUP.md.

You can stop at any point and carry on another day. You do not have to answer everything: until you rule on a case, the five commitments apply as written, and the assistant stops and asks you.

## Where your answers go

| What | Where | Tracked by Git? |
| --- | --- | --- |
| Your rulings and short rules | `Shaka Ethics.md`, so every session loads them | **Yes** |
| Your exact words, dates and any private background | `outputs/shaka/DECISIONS.md` | No |
| Emergency list, incidents, audit register, reviews | `outputs/shaka/` | No |

`Shaka Ethics.md` is a tracked file. If your copy of this project ever goes to a public repository, your rulings go with it. Keep names, health, family and money details out of the rulings themselves and in `outputs/shaka/`, and check before you push.

## Maintenance

* Keep this folder generic: questions and blank templates only. Filled copies go in `outputs/shaka/`, never here.
* When a question is added, removed or renumbered, update the counts in this file, SETUP.md, the README and Shaka Ethics.md in the same change.

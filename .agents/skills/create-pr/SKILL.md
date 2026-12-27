---
name: create-pr
description: >-
  Use this skill when the user asks to create a pull request (PR), push changes
  for review, or asks "buat pr", "buat pr dan push", or "open a PR".
---

# Create Pull Request Workflow

Create a clean, well-scoped pull request on GitHub based on the latest remote base branch (`master`).

## Steps

1. **Inspect repository state**
   - Check working tree, current branch, and remote tracking status:
     ```pwsh
     git status
     git branch --show-current
     git remote -v
     ```
   - Verify GitHub CLI authentication:
     ```pwsh
     gh auth status
     ```
   - If the user's changes should be excluded from unrelated local edits, confirm or stage only the intended files.

2. **Check base branch sync**
   - Fetch the latest remote base branch (`master`) if needed and inspect commits ahead of the current `HEAD`:
     ```pwsh
     git fetch origin master
     git diff --stat HEAD..origin/master
     ```
   - Ensure there are no conflicting changes between modified files and `origin/master`.

3. **Create a feature branch from `origin/master`**
   - Use a descriptive lowercase, hyphenated branch name with a conventional prefix (`feat/`, `fix/`, `refactor/`, `chore/`, `docs/`).
   - If you are currently on `master` (or behind `origin/master`) with uncommitted changes:
     ```pwsh
     git stash push -m "pr-temp" -- <paths>
     git checkout -B <branch-name> origin/master
     git stash pop
     ```
   - If already on a dedicated feature branch based on `origin/master`, stay on it.

4. **Verify relevant tests**
   - Run the relevant unit tests for the modified area before committing (for example, `KomikuParsingTests` when modifying Komiku):
     ```pwsh
     dotnet test "tests\UnitTests\UnitTests.csproj" --no-restore --filter "FullyQualifiedName~<TestFilter>" --nologo -v minimal
     ```
   - Do not open the PR with failing tests unless the user explicitly instructs otherwise.

5. **Commit changes**
   - Stage only the intended files (never commit secrets, `.env` files, or build artifacts).
   - Use a Conventional Commits message:
     - `feat(<scope>): <short summary>`
     - `fix(<scope>): <short summary>`
     - `refactor(<scope>): <short summary>`
     - `chore(<scope>): <short summary>`
   - Commit:
     ```pwsh
     git add <paths>
     git commit -m "<type>(<scope>): <summary>"
     ```

6. **Push branch and create PR**
   - Push the branch with upstream tracking:
     ```pwsh
     git push -u origin <branch-name>
     ```
   - Create the PR with `gh pr create` targeting `master`, including a clear summary, bullet list of changes, and verification results:
     ```pwsh
     gh pr create --base master --head <branch-name> --title "<type>(<scope>): <summary>" --body "## Summary
     <concise description>

     ## Changes
     - <file/component>: <what changed>

     ## Verification
     - <command run and result>"
     ```

7. **Switch back to `master`**
   - After the PR is created successfully, checkout back to `master`:
     ```pwsh
     git checkout master
     ```

8. **Report back**
   - Share the branch name, commit hash/message, PR URL, list of changed files, and confirm the current branch is back on `master`.

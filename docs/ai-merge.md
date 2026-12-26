# AI-assisted conflict resolution

The optional plugin in `plugins/DiffWeave.Plugins.OpenCode` adds two assistants to the *Assistants* panel:
**Ollama** and **Claude**. Both run through [OpenCode](https://opencode.ai), which holds the provider accounts.
DiffWeave itself still contains no model calls; without the plugin nothing changes.

The plugin uses [OpenCodeDotNet.Sdk](https://github.com/opencode-dotnet/opencode-sdk-dotnet), a community SDK that is
not affiliated with OpenCode, and OpenCode's *experimental* text generation route. An OpenCode update can break it.

## Set up

1. Install or update OpenCode: `npm install -g @opencode/cli@latest`. Tested with 2.0.26 and 2.6.7.
2. Ollama: start it and pull a model. OpenCode finds it on its own.
   Claude: run `opencode` and connect Anthropic with `/connect`.
3. Build the plugin and copy its output folder to a folder of its own in the plugin directory
   (`%APPDATA%\diffweave\plugins\opencode` on Windows, `~/.config/diffweave/plugins/opencode` elsewhere):

   ```sh
   dotnet build plugins/DiffWeave.Plugins.OpenCode -c Release
   # output: artifacts/bin/DiffWeave.Plugins.OpenCode/release
   ```

4. Restart DiffWeave or reload the plugins.

## Use

![AI proposals for a three-way merge](images/ai-merge-dark.png)

Open a three-way merge and *View › Assistants Panel*, choose an assistant, optionally type an instruction
("keep both log lines"), then *Run on current conflict*, *All unresolved* or *Whole file*. The model is shown below the assistant; open the list to
load the available ones and pick another. Each proposal shows a rationale, the
model's own confidence and a preview. Nothing changes until you accept, and accepting can be undone. The confidence is
the model's guess, not a measurement: read the preview.

*Whole file* sends the complete merge in one request. It resolves the conflicts consistently and may also propose changes
to parts that merged without a conflict but no longer fit, such as a call to a function the other side renamed.

If a region changes while the assistant is working, its proposal is marked *Out of date* and is not applied.

## What is sent

Before the first request to a destination, DiffWeave shows who receives the data and what is sent, and asks. The answer
is remembered while that merge is open. For each conflict the plugin sends its base, left and right text, some lines of
the merged text around it, the file name without its folder, the language and your instruction. *Whole file* sends the
complete merged text and all changes, and asks separately. There is no redaction:
do not send conflicts that contain secrets.

OpenCode runs as a private process in an empty folder for the duration of a run. The model gets no tools.

## Settings

In `plugin-settings.json` in the DiffWeave configuration directory (reload the plugins after editing):

```json
{
  "plugins/diffweave.opencode/ollamaModel": "qwen3.5:9b",
  "plugins/diffweave.opencode/claudeModel": "claude-sonnet-5-6"
}
```

| Key | Default | Meaning |
| --- | --- | --- |
| `ollamaModel` | first local model | Cloud models run on Ollama's servers and are used only when named here: `NAME:cloud`, or `ollama-cloud/NAME` for the Ollama Cloud account connected in OpenCode. |
| `claudeModel` | `claude-sonnet-5-6` | An Anthropic model id known to OpenCode. |
| `contextLines` | 30 | Lines of merged text sent before and after a conflict. |
| `maxPromptCharacters` | 60000 | Larger conflicts are skipped with a message. |
| `timeoutSeconds` | 180 | Limit per conflict. |
| `command` | `opencode` on the PATH | Path of the OpenCode executable. |

Local reasoning models can take minutes per conflict on a small GPU. Ollama may also load a model with a small context
window (4096 tokens is common) and cut longer prompts; raise `OLLAMA_CONTEXT_LENGTH` or lower `contextLines`.

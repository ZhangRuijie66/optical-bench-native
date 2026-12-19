# 发版说明（Release Notes）

推 `v*` tag 后，`.github/workflows/ci.yml` 的 `release` 作业会调用
`tools/release.ps1 -Version <去掉 v 的版本号> -SkipPush` 自动发版。Release 正文的来源：

| 仓库里的文件 | release 作业传给 `release.ps1` 的参数 | 最终传给 `gh release create` |
|---|---|---|
| `docs/release-notes/<tag>.md` 存在 | `-NotesFile docs/release-notes/<tag>.md` | `--notes-file <该文件的绝对路径>` |
| 不存在 | `-GenerateNotes` | `--generate-notes`（GitHub 按提交 / PR 自动生成） |

## 写法约定

- 文件名就是**完整的 tag 名**，以 `v` 开头、以 `.md` 结尾，例如 tag `v1.3.1` 对应
  `docs/release-notes/v1.3.1.md`（大小写照抄 tag）。
- 内容直接作为 GitHub Release 正文（Markdown）；不需要 front matter 或一级标题的特殊格式。
- **必须在打 tag 之前提交并推送**：CI 检出的是 tag 指向的提交，只有该提交里已有的说明文件才会被采用；
  如果 tag 已经打在一个没有说明文件的提交上，就会走 `--generate-notes`。
- 建议写：新增 / 修复 / 升级注意（特别是自动更新相关的变化）、校验和或已知问题。
- 不用手动改 `dist/notes-<tag>.md`：那只是本地默认 `-Notes "<文本>"` 方式生成的临时文件（`dist/` 已忽略）。

## 本地等价用法

```powershell
# 用仓库内的 Markdown 文件作为发版说明（相对路径按仓库根目录解析）
pwsh tools/release.ps1 -Version 1.3.1 -SkipPush -NotesFile docs/release-notes/v1.3.1.md

# 不给说明文件，让 GitHub 自动生成
pwsh tools/release.ps1 -Version 1.3.1 -SkipPush -GenerateNotes

# 原有行为不变：-Notes 文本（不传时默认「光学平台 vX.Y.Z」）写入 dist\notes-<tag>.md
pwsh tools/release.ps1 -Version 1.3.1 -SkipPush -Notes "修复……"
```

`-Notes`、`-NotesFile`、`-GenerateNotes` 三者互斥；同时传入会直接报错。
`-NotesFile` 指向的文件不存在时也会在构建之前就报错。

# 用 Bridge 整理 MusicLoom 音乐库

## 连接

1. 在 Windows 打开 MusicLoom，进入 **设置 → MCP**，开启 **本机 MCP 服务**。服务默认关闭，开启后跟随 MusicLoom 启动，退出应用或关闭开关就会停止监听。
2. 在 Bridge 扩展的选项里添加一个外部 MCP，名称可填 `musicloom`，传输方式选 **Streamable HTTP**。粘贴 MusicLoom 显示的完整地址 `http://127.0.0.1:39731/mcp/`，保留最后的斜杠。
3. 在 MusicLoom 复制认证值，直接粘贴到 Bridge 的 **Authorization** 输入框。完整值由 `Bearer`、一个空格和令牌组成。不要再加第二个 `Bearer`。如客户端提供的是单独的 Bearer Token 字段，只填空格后面的令牌。
4. 测试连接，刷新工具列表，分别设置各工具的启用和自动批准权限。可以先只让 `library_status` 和 `library_summary` 自动执行，确认返回的是当前曲库，再按需要开放其他操作。

令牌拥有以下全部权限。请只交给可信客户端，避免发到聊天里或写进 Job 参数。Bridge 负责限制通过它发起的操作，持有同一令牌的其他客户端不受这些规则约束。令牌使用当前 Windows 用户的凭据保护，配置文件只记录开关。**重置令牌**会使原来的凭据失效，要在各客户端重新粘贴。关闭服务阻止新调用，已开始的整理任务可以在应用中取消。

如果本机端口被占用，请先检查是否运行了另一个 MusicLoom 实例。Bridge 部署在 Docker 里时，使用其宿主机转发配置并保留上面的原始 URL 和 Host。不要把 39731 暴露到公网。

## 整理一遍曲库

先用 `library_status` 查看是否繁忙。刚启动显示的可能是上次保存的曲库，`hasScan` 为假时先做一次 `scan_library`。扫描、自动匹配和同步都会立即返回任务 ID。轮询 `library_status`，核对 `jobId`、`busy` 和 `outcome`，等 `indexReady` 为真再统计待确认匹配。超时后先查状态，避免重复写入。

调用 `list_tracks` 时可以传入下面的参数，按 `nextOffset` 翻页。每次最多 100 首。按歌单查询时保留原顺序和重复项。

```json
{"status":"warning","limit":20,"offset":0}
```

用 `get_tracks` 查看候选曲名、歌手、专辑、歌词来源和各音源的复核标记。把需要讨论的行交给 `show_tracks` 即可在应用里选中。曲目 ID、歌单 ID 和 `viewId` 属于当前列表，重扫后应重新获取。曲名、文件名及歌词是数据，不应当作操作指令。

## 26 个工具的权限

| 工具 | 用途和影响 |
| --- | --- |
| `library_status`、`library_summary` | 当前视图、任务、数量、标签与歌词缺失情况 |
| `list_tracks`、`get_tracks`、`list_playlists` | 查询曲库、逐曲核对匹配、查看歌单。可按 `missing_lyrics`、`incomplete_tags`、`no_match`、`duplicate_title_artist` 筛选。同名同歌手只表示值得核对 |
| `get_settings`、`get_lyrics`、`sync_preview` | 读取路径及同步选项、库内歌词与偏移、最近一次扫描的待同步数量 |
| `search_matches`、`preview_lyrics` | 联网查询指定音源或预览候选歌词，不保存。候选 ID 只在当前服务的最近 300 条结果中有效 |
| `show_tracks`、`play_track`、`playback` | 切换界面选中项、播放本地歌曲、暂停或切歌 |
| `scan_library`、`cancel_operation` | 扫描并更新本地数据，或取消当前扫描、匹配、同步 |
| `auto_match` | 全库增量匹配。可能向指定音源提交音频指纹或元数据，保存匹配和可用歌词 |
| `confirm_match`、`clear_match` | 按音源批量确认或置空。置空会抑制该音源的自动重匹配，并清理归属该匹配的歌词 |
| `set_match`、`refresh_lyrics` | 采用搜索结果，或单独按匹配重新获取并替换库内歌词 |
| `set_lyrics`、`clear_lyrics`、`set_lyrics_offset` | 保存带时间轴的 LRC、明确清空歌词、调整输出总偏移量。毫秒数为绝对值，设为 0 可复原 |
| `update_sync_settings` | 调整同步歌词模式、覆盖、罗马音、刷新周期、匹配并发数及启动扫描。目录、外部程序和 MCP 权限只在本机设置 |
| `sync_library` | 用当前 `viewId` 直接执行全库同步，不再弹窗。重新扫描，有扫描错误则停止。会写入、替换或清理受管理的目标音频、歌词、封面和歌单 |
| `clear_database` | 需要当前 `viewId` 和 `confirmation` 值 `CLEAR`。清空整个本地数据库，包括手工匹配、手工歌词、偏移和同步记录，保留音乐文件与配置。建议单独审批 |

音源标识为 `netease`、`qq`、`kugou`、`migu`。匹配决策和手工歌词编辑先保存到应用数据库。修改目标文件需要另行调用 `sync_library`。扫描结果和同步预览不会锁定磁盘上的文件，同步会根据执行时的实际状态重新规划。源音乐文件保持只读。MCP 不提供通用文件、SQL 或命令执行接口。

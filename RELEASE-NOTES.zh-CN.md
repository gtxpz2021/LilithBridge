# LilithBridge v0.5.4-beta · 2027-01-01

[**下载 Windows 一键安装器**](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.5.4-beta/LilithBridge-Setup-0.5.4-beta-cn37-3f8c282c.exe)　·　[三步开始](https://github.com/gtxpz2021/LilithBridge/blob/v0.5.4-beta/QUICK-START.md)　·　[从旧版升级](https://github.com/gtxpz2021/LilithBridge/blob/v0.5.4-beta/UPGRADE-COMPATIBILITY.zh-CN.md)

适用于 Steam《不/存在的莉莉丝》**Windows x64 · Mono**。从 [v0.5.3-beta](https://github.com/gtxpz2021/LilithBridge/releases/tag/v0.5.3-beta) 升级，请先退出游戏和舞台，备份实际使用的资料目录，再运行上面的 Setup，核对位置后点「一键更新」。已有语音包可以继续用。

> **旧玩家请留意记忆的写法。** 平常说「帮我记一下」仍然可以聊天。想确定地留下一条记录，请单独发一行 `记住：猫的名字叫豆包。`，看程序状态栏的结果。[更正、收起与限制提及](https://github.com/gtxpz2021/LilithBridge/blob/v0.5.4-beta/NORMAL-USE.zh-CN.md#memory)

## 后来，你又说了一句

假如你问她，还记不记得常去的那家书店。她想起你说过，那里的旧书很便宜。

「再后来呢？我说过四点钟要去的。」

这一回，刚才的问题和你补的「四点钟」可以一起帮她找。她也可以沿着旧答往后翻，看见你后来才说的那一句。

**「店里的猫一到四点就会在门口等我。」**

这就是我们想给她的机会。她可以重新想想你那阵子为什么总去，问一句猫怎么样了，也可以继续听你讲。这个例子是设想，每次能读到什么、怎样回答，仍取决于具体的记录、许可和模型。

### 一段往事，能多翻几页

- **补一句也能接着找。** 先问一件事，再补一两个细节。条件合适时，旧问题、她当时已经说出的回答和你后来的补充可以按顺序一起回来。中间缺了一句，会保留缺口。
- **从一句话翻到她当时的想法。** 她可以顺着自己曾经引用过的原话，找到那篇笔记和另一处出处。重读后可以补个条件、改口，或者保留另一种解释。被更正、收起或不再允许读取的材料要重新核对。
- **刚想过的事能赶上下一句。** 游戏还开着时，她在两次交谈之间刚写下或修订的想法，有机会随下一次来话送到。你先开口也不用等她把笔记写完。
- **可以只做一个小动作。** 在普通对话里，她可以安静地结束这一轮，或者只做当前姿势允许的动作。这个选择随回答一起作出，不另发一次动作请求。连接失败仍按失败处理。

### 上次那一版，后来怎样了

| 可以试试 | 这次多了什么 |
| --- | --- |
| 从「⋯ → 历史记录与稿页 → 稿页」挑几行，点「聊选段」 | 有完整记录时，她可以翻到写下这一版时的交谈，也能分清你只是指了一页，还是又说了些什么。续同题前要核对版号，旧稿也可以另起一篇。 |
| 在晒印窗的纸还没定影时，聊聊另一种摆法 | 她可以拿副本试晒，比较不同结果，再从试片继续试。原纸上的时间照走。 |
| 和她试试《窗边的两小节》 | 她可以从工作台取出这份可改写的曲谱，点格子、改轻重、叠和弦。支持合玩的页面可以「递给莉莉丝」，一起动过手后「收下这一版」，再从同版页面「翻合玩信笺」。 |

曲谱是她能取用的程序模板。房间、工作台、舞台和模型工具需要可用，具体作品支持的操作各有不同。她给自己留的打算也可以有好几件。准备递给你的纸条可以逐张暂缓、恢复或撤下。

### 设置、费用与稳定性

- 普通聊天仍按设置归档，**取消每轮回复后的独立记忆提取**。云端模式下，「模型与资料 → 推荐使用设置」可分开调整普通记忆和反思。提供方后台许可在「后台与费用」。查阅、反思、主动活动和制作仍可能消耗额度。
- OpenAI API 的对话与后台模型列表可以分别刷新。ChatGPT 登录选用 GPT-6.3 Astra 时，界面提供低、中、高、很高和跟随计划默认，实际可用项以账户为准。
- 修正了查阅后续答时可能误判来源失效的问题。常规两次查阅后，第二次已经定位到具体目标时，还有一次定向续读机会。改写过的游戏选项按实际显示的文字记录，关闭、超时与点选分开处理。
- 减少取消插话后的反复检查，把一部分间隙工作移到后台，给打字和听写让路。

### 更快地找回旧话

聊得久了，找一句旧话可能要从几千条记录里挑。比如你补了一句「四点钟」，她要找出哪几段往事值得再读，还要核对当时谁说了什么。

- **找线索时**，同一份上下文只建一次历史目录。候选很多时，程序借助已有的词语索引，直接找出哪些记录提到了「四点钟」。筛掉相似的片段时，也省去了反复复制整段对话和出处的开销。
- **再翻一页时**，程序可以复用同一次查阅里核对过的目录信息。重读旧稿时，仍逐字节检查内容，没变的稿子可以沿用已核实的版本关系。来源、更正和权限每轮照查，关联较弱的经历和她对你们关系的理解也仍有机会被选中。

| 同机分项测试 | 优化前的中位耗时 | 优化后的中位耗时 |
| --- | ---: | ---: |
| 缓存预热后，逐字节核对 1,913 份旧稿 | 217 ms | **68 ms** |
| 索引已建好，从 4,386 条合成候选中挑选相关片段 | 86 ms | **35 ms** |

两项分别计时。第二项不含建库和向量查询。它们衡量的是找材料时的局部开销，不能相加来估计第一句气泡能早出现多久。

### 缓存与等待时间

她写完一段小程序、拿到结果，再把它存成稿子，同一轮里可能要请求好几次模型。后续请求开头的内容保持一致，服务端就有机会复用已经处理过的输入。

**DeepSeek 用户无需改设置。** 以前，每多一份结果，保存结果和写稿这两个工具的说明就可能跟着变。现在，具体编号由工具回执给出，说明文字保持稳定，执行前仍会检查编号是否属于本轮、结果是否可用。

开发时用 `deepseek-flash` 做了两组非流式短请求对照。合并统计工具返回后的续答请求，**缓存读取占输入 token 的比例从 40.29% 升至 78.36%**。两组耗时一快一慢。读取占比不能直接换算成整轮提速或费用折扣。

<details>
<summary><strong>缓存数据怎么算？ChatGPT 登录也有变化吗？</strong></summary>

**DeepSeek**　两组共发 8 次请求。每种写法先发起一次请求，再带上工具结果续答一次。比较其中的 4 次续答，旧写法从缓存读到 4,224 / 10,483 个输入 token，新写法读到 8,192 / 10,454。4 次起始请求都没有缓存读取。

**ChatGPT 登录**　同一轮里复用 WebSocket 连接仍在试验，标准启动默认关闭，OpenAI API 密钥也不走这条路径。一次开启试验的 Astra xhigh 实机对话中，4 次工具续答都读到了缓存，读取占续答输入的 97.58%。计入 6 轮对话各自的首次请求后，10 次主请求合计为 57.66%。这是一次观察，没有同条件的前后对照。

[技术附录里的实现与测量范围](https://github.com/gtxpz2021/LilithBridge/blob/v0.5.4-beta/docs/TECHNICAL-NOTES.md#等待和缓存)

</details>

<details>
<summary><strong>语音、旧游戏、隐私和回退</strong></summary>

首次装本地语音，把 [分卷 001](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.4.1/LilithBridge-VoicePack-v1.zip.001) 和 [分卷 002](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.4.1/LilithBridge-VoicePack-v1.zip.002) 放在安装器旁，无需解压。[语音包校验值](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.4.1/VOICEPACK-SHA256SUMS.txt)

- 新装可先取消本地检索，进游戏后再配置对话服务。本机 Qwen3.5 9B 试用模型没有随包提供。
- 旧 IL2CPP 游戏请继续使用 [v0.5.1-beta](https://github.com/gtxpz2021/LilithBridge/releases/tag/v0.5.1-beta)。Steam 已切换到 Mono 时请手动运行新版 Setup。新版舞台要和插件搭配使用。
- **回退程序不会还原个人进度、配置和记忆。** 旧版读不了多份留话、合玩格子或反思记录时，向导可能阻止降级。请保留升级前的完整备份。
- 获准的旧话、作品和按需截图可能发给云端服务。早期模板首次迁移可能开启看屏和重访想法，请核对[隐私和开关](https://github.com/gtxpz2021/LilithBridge/blob/v0.5.4-beta/NORMAL-USE.zh-CN.md#settings)。

</details>

<details>
<summary><strong>六份下载、源码和校验值</strong></summary>

| 文件 | 用途 |
| --- | --- |
| [Windows Setup](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.5.4-beta/LilithBridge-Setup-0.5.4-beta-cn37-3f8c282c.exe) | 新装与升级 |
| [更新 ZIP](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.5.4-beta/LilithBridge-installer-0.5.4-beta-cn37-3f8c282c.zip) | 向导检查更新和切换版本 |
| [源码 ZIP](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.5.4-beta/LilithBridge-source-0.5.4-beta-cn37-3f8c282c.zip) | 随版源码与构建说明，未附游戏本体 |
| [SHA256SUMS.txt](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.5.4-beta/SHA256SUMS.txt) | 核对其他五份下载 |
| [许可与对应源码](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.5.4-beta/LilithBridge-Licenses-0.5.4-beta.zip) | [BCL 覆盖层、第一作资料、语音与模型的待核实事项](https://github.com/gtxpz2021/LilithBridge/blob/v0.5.4-beta/LICENSE-STATUS.md) |
| [AGENTS.md](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.5.4-beta/AGENTS.md) | 协助排查与开发的 AI 助手指南 |

插件 `3f8c282c` · 舞台 `8a6c4b5e` · 安装器 `0.1.5.37` · BepInEx `5.4.23.6`

[完整代码变更](https://github.com/gtxpz2021/LilithBridge/compare/v0.5.3-beta...v0.5.4-beta)　·　[架构与设计](https://github.com/gtxpz2021/LilithBridge/blob/v0.5.4-beta/ARCHITECTURE.md)　·　[问题反馈与脱敏](https://github.com/gtxpz2021/LilithBridge/blob/v0.5.4-beta/FEEDBACK.zh-CN.md)

</details>

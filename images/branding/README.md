# NPDownloader 图标

斜切的下载箭头落向开放式托盘。箭头顶部与托盘右缘使用相近的角度，两者之间保留透明开口。标准版和简化版均由两条闭合矢量路径组成。

渐变从 NPEduTools 青绿 `#147D68` 经过 NPEduConsole 冷蓝 `#2668B2`，落到 NPClassworks 暖橙 `#D97732`。蓝橙之间用 `#766595` 和 `#AE6D78` 过渡。单色版采用 `#202E35` 和 `#FFFFFF`。

| 资产 | 用途 |
| --- | --- |
| `npdownloader-logo.ai` | Illustrator 2026 的原生母版。四个画板分别为标准、简化、深色和白色。路径与渐变节点可编辑。 |
| `npdownloader-logo.svg` | 标准彩色标志，背景和内部开口透明。 |
| `npdownloader-logo-small.svg` | 小尺寸版。加粗箭杆、加宽开口并简化托盘右缘。 |
| `npdownloader-logo-mono.svg`、`npdownloader-logo-mono-light.svg` | 深色与白色轮廓。深底上的极小图标可用白色版。 |
| `png/` | 透明彩色 PNG 为 16、20、24、32、48、64、96、128、256、512、1024 px。64 px 及以下使用简化版。另有单色 PNG 和 256 px 简化对照。 |
| `npdownloader.ico` | Windows 八帧图标。16、20、24、32、48、64 px 为 BGRA DIB 和透明掩码，128、256 px 为 RGBA PNG。 |
| `npdownloader-preview.png` | 实际导出图的深浅背景对照、渐变来源及 1:1 像素预览。 |

AI 原生母版可重开，包含 8 条路径、4 个可编辑渐变填充和 0 个栅格或置入对象。四份 SVG 各有两条路径。ICO 八帧已解码，RGBA 与对应 PNG 完全一致，箭头与托盘之间每帧均有完全透明的像素。检查数据在 `source/validation.json`。

制作文件集中于此目录，Windows 程序和安装器接入另行处理。

重建时先运行 `source/build_vectors.py`，在 Illustrator 中运行 `source/export-illustrator.jsx`，再用 Pillow 运行 `source/package_exports.py`。系列色来源图取自同级产品仓库的品牌素材目录。

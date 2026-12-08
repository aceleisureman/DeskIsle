# Noto Sans SC

本目录包含 Noto 官方发布的简体中文区域静态 OpenType 字体，版本 2.004。
字体未经修改，各文件含 31,036 个字形，内置 Regular (400)、Medium (500)、Bold (700) 三种字重。
其他字重由 WPF 按字体族匹配，不另外修改控件现有字重或字号。

来源与各文件 SHA-256 校验值见 `SOURCE.json`，SIL Open Font License 1.1 全文见 `OFL.txt`。
原始字体文件内的版权信息保留。字体与许可随软件分发，不安装到 Windows 字体目录。

字体以 WPF Resource 嵌入 `DesktopOrganizer` 程序集，由 `Views/AppStyles.xaml` 中唯一的 `UIFont` 资源引用；应用和界面检查共用此资源字典。
主面板、设置窗口与内嵌设置页、快捷启动、任务栏入口、WPF 菜单、提示框及添加工作目录对话框共用该资源。
`Segoe Fluent Icons` 用于图标字形，不应替换为正文字体。

发布时必须保留本目录的 `OFL.txt`。

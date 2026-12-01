# 专注白天背景

浅色专注页及结算页统一使用 `Assets/Images/focusPage/c1.png`（1255×1038）。
`FocusTheme.Light.xaml` 中的 `FocusSceneBackground` 是唯一背景来源，两种页面共用此资源。
已移除 a2、a3 叠加层、渐变样式和透明度转换器，背景不随计时进度变化。
a1、a2、a3 原始图片仍保留在源码中。

背景继续通过 `FocusSceneBackgroundPanel` 等比缩放、底部对齐并覆盖视口，白天使用图片水平中心取景，使前景草坡两侧高度协调；夜间保留原有取景。
暗色专注页和结算页继续使用 `dark_background02.png`。
人物、阴影、落叶、完成动画、主题切换及计时业务逻辑保持原有实现。

现有 `FocusDayBackgroundPresentationTests` 已调整为检查单图背景在 5 分钟、60 分钟会话中、
暂停恢复、主题切换、结算、再次专注及后台会话重绑定后的稳定性，采样实际 WPF 渲染像素。
`FocusSceneBackgroundCompositionTests` 检查不同窗口尺寸下的等比缩放、视口覆盖及布局稳定性。

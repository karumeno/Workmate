# 本地附件处理

Workmate 保存原始附件，并为可检索内容建立索引。文档转换由 MarkItDown 等本机组件完成。图片、扫描件和缺少可用文本的页面可以交给 PaddleOCR。LibreOffice 用于需要 Office 转换能力的场景。

## 准备组件

从下载中心安装所需组件。检查下载大小、安装状态及可用空间。MarkItDown 与 PaddleOCR 使用共享 Python 环境。LibreOffice 自带的运行环境由其安装程序管理。

## 判读结果

- 用已知短语搜索附件，确认命中的是附件文字，再打开原件核对上下文。
- 对扫描 PDF，检查具体页的结果。缺失页需要核对 PDFium、OCR 组件及源文件是否能打开。
- 对表格、编号、金额和日期，尤其要核对小数点、负号和合并单元格。

[批量处理](COMPANY_AI_BULK_UPLOAD.md)介绍任务计数和失败排查。

# 重大更新同步工作流规则

当仓库发生以下任一重大更新时，提交推送与发版前必须同步检查并更新工作流配置：

- 新增或变更原生模块、编译选项或产物
- 新增、替换或调整模型资产与拉取/打包脚本
- 变更资源格式、目录结构、索引文件或便携包必备文件
- 新增或变更架构门禁、校验脚本或发布基线检查
- 新增或调整构建/打包参数或环境变量
- 新增或变更核心测试集与验收流程

必检与同步清单：

- `.github/workflows/ci.yml`
- `.github/workflows/exp-release.yml`
- `tools/check_workflow_coverage.py`

提交前请按根目录 `AGENTS.md` 执行完整的本地 CI 对齐检查（包含 `pre-commit` 钩子、`tools/check_fr_dp_matrix.py`、`tools/check_workflow_coverage.py`、Ruff 静态检查、Python 隔离测试及 `.NET` 构建/测试）。工作流同步细节见 `docs/workflow-sync-rule.md`。

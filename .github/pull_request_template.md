## 改动说明

- 简述本次变更的目标与核心修改：

## 验证清单

- [ ] `cargo clippy --workspace --all-targets -- -D warnings` 零告警
- [ ] `cargo test --workspace` 全部通过
- [ ] 如修改前端，已验证 `node --check web/app.js` 且无控制台错误
- [ ] 如新增或修改高校预设（`assets/presets/schools.json`），已确认协议/字段无误且不含真实凭据或未授权私有信息
- [ ] 确认本次提交不包含任何真实学号、密码、DPAPI 密文或本机路径

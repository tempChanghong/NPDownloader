# Cloudflare R2 下载防护

适用于 `storage.newfires.top` 的 NPDownloader 公开发行件。学校终端直接发匿名 HTTPS 请求，安装包由 Cloudflare/R2 提供。使用 R2 Standard，保留本地签名 EXE 和离线组合包。先在 Cloudflare 核实此下载域名的现有用途与规则，再按下列顺序启用。发布令牌限定在发行桶中，签名私钥留在发行端，确认 `r2.dev` 公共开发 URL 和多余的公开下载域名均已关闭。 [R2 公共入口](https://developers.cloudflare.com/r2/buckets/public-buckets/)

## 1. WAF 自定义规则

创建 Block 规则。固定清单如下。启用前把实际在供的 EXE、ZIP、`.npupdate.zip` 的**精确绝对路径**加进同一个 `in` 集合。此模板原样使用只开放清单。应从要上线的发行清单取路径，同时保留仍在服务的历史版本。预先添加新路径，再发布引用该路径的清单。若域名还有其他公开用途，先补齐合法路径。 [WAF 自定义规则](https://developers.cloudflare.com/waf/custom-rules/)

```text
(http.host eq "storage.newfires.top" and (
  not ssl or
  not (http.request.method in {"GET" "HEAD"}) or
  http.request.uri.query ne "" or
  not (raw.http.request.uri.path in {
    "/npedutools/software.json"
    "/npeduconsole/console-release.json"
    "/npeduconsole/console-installer.json"
    "/npeduconsole/console-installer.json.sig"
    "/npdownloader/stable/latest.json"
  })
))
```

按原始路径比较，避免 URL 规范化把同一个对象的多种路径写法都放行。下载地址按实际发行件固定命名，保留正常的 `Range` 请求头。用真实客户端核对路径和查询参数。外部镜像由各自的域名规则管理。 [原始 URI 路径字段](https://developers.cloudflare.com/ruleset-engine/rules-language/fields/reference/raw.http.request.uri.path/)

## 2. 清单按 IP 限流

在 **Rate limiting rules** 中选 Block，响应采用默认的 HTTP 429。Free 当前提供 1 条、10 秒计数窗口、10 秒阻断、按 IP 计数，且无法排除缓存命中。Free 匹配字段只有 Path 和 Verified Bot，请先核实同一区域各子域没有下列同路径的其他业务。发现重名时先保留规则禁用；支持 Host 字段的套餐可在表达式前并上 `http.host eq "storage.newfires.top"`。 [套餐与字段](https://developers.cloudflare.com/waf/rate-limiting-rules/) · [429 响应](https://developers.cloudflare.com/waf/rate-limiting-rules/parameters/)

```text
http.request.uri.path in {
  "/npedutools/software.json"
  "/npeduconsole/console-release.json"
  "/npeduconsole/console-installer.json"
  "/npeduconsole/console-installer.json.sig"
  "/npdownloader/stable/latest.json"
}
```

共用公网出口的学校先测集中启动与安装确认高峰。候选阈值为 **800 次／IP／10 秒**，若观测到的最大 10 秒窗口超过一半，先提高阈值或延后启用。此阈值只针对清单，不给下载套浏览器挑战。计数以 Cloudflare 机房为范围，分布式流量可跨计数器，仍需止损开关。 [计数范围](https://developers.cloudflare.com/waf/rate-limiting-rules/request-rate/)

## 3. Cache Rules

| 匹配条件 | 配置 |
| --- | --- |
| 下载域名和上述五个精确清单／签名路径 | Bypass cache。R2 对这些对象设置 HTTP 元数据 `Cache-Control: no-store`，保留安装前新读及撤包行为。 |
| 下载域名和已放行的精确版本包路径 | Eligible for cache。成功响应使用对象元数据 `Cache-Control: public, max-age=86400, immutable`，Edge TTL 与 Browser TTL 尊重源站；相同 URL 的发行字节固定。 |

两条规则的路径集合不得重叠。检查既有全域 Cache Everything、状态码 TTL 和过期内容服务规则，确保清单确实绕过、4xx 不会长期遮住新上传对象。若某个 Console 固定清单指向的 EXE 或 ZIP 会在相同路径覆盖，先让它绕过缓存，等使用不可变路径后再纳入长缓存。Free、Pro、Business 的单对象缓存上限为 512 MB，发布件在限额内也要以实测命中为准。 [Cache Rules](https://developers.cloudflare.com/cache/how-to/cache-rules/settings/) · [默认缓存与大小上限](https://developers.cloudflare.com/cache/concepts/default-cache-behavior/)

## 4. 止损和回退

另建一条 WAF 自定义规则，置于下载域规则上方并默认禁用，动作选 Block。出现异常时只启用这一条，其他站点与学校 KV 继续服务。

```text
http.host eq "storage.newfires.top"
```

在 R2 桶的 Metrics 看 `GetObject`、`HeadObject` 和与 Class B 相关的操作量，同时开启账户预算邮件告警。可用 **15 分钟超过 10 万读取且无对应发版或校园操作** 作为人工止损的起始调查线，按真实基线校准。确认滥用仍在推高回源时启用止损规则，记录时间和读请求量。止损期间用原本的内置安装或本地签名 EXE。恢复前先修规则并验证正常客户端，只关闭止损规则。预算通知有延迟，R2 当前无原生消费硬上限。 [R2 Metrics](https://developers.cloudflare.com/r2/platform/metrics-analytics/) · [账单告警及消费上限](https://developers.cloudflare.com/billing/manage/spend-management/)

## 上线前核对

- 在单一校园出口用真实客户端核对三款软件能读到当前发行、合法包能验签、陌生路径和多余查询被挡。在启用严名单前保留旧规则配置，以便只退回该条。
- 对每种实际版本包核对字节数、SHA-256 和 `CF-Cache-Status`，确认重复请求可命中。发布新包时先放行并核对不可变对象，再发布清单。撤包时先更新签名清单，随后从白名单移除撤下的包并清理对应缓存。
- 模拟单笔清单限流和止损，分别确认 Downloader 的本地签名 EXE 可选，其他站点及 KV 正常。无需对公开域发并发压测。
- 本地可用 `NPDownloader.Core.Tests.exe --self-upgrade-https localhost` 验证重复检查、429、取消、下一次显式重试和确认阶段的新读。该测试不验证 Cloudflare 的线上规则或校园网延时。

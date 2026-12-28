using BD.WTTS.Enums;
using BD.WTTS.Models;

namespace BD.WTTS.Services;

/// <summary>
/// 仅保留 GitHub 相关的加速项目，过滤服务端下发以及本地缓存中的其他加速项目。
/// </summary>
internal static class GitHubAccelerateFilter
{
    static readonly string[] Keywords = ["github", "ghcr.io"];

    /// <summary>
    /// 服务端规则缺失、但 GitHub 日常使用必需的域名（git clone / zip 下载 / gist raw / GitHub Packages / 容器镜像）。
    /// </summary>
    static readonly (string Domain, string Id)[] SupplementalDomains =
    [
        ("codeload.github.com", "6c0d3a2e-3a2b-4b1e-9a55-2f1b0f0c0d01"),
        ("gist.githubusercontent.com", "6c0d3a2e-3a2b-4b1e-9a55-2f1b0f0c0d02"),
        ("pkg-containers.githubusercontent.com", "6c0d3a2e-3a2b-4b1e-9a55-2f1b0f0c0d03"),
        ("ghcr.io", "6c0d3a2e-3a2b-4b1e-9a55-2f1b0f0c0d04"),
    ];

    const string SupplementalGroupName = "GitHub 补充加速";

    static bool IsMatch(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return false;
        foreach (var keyword in Keywords)
        {
            if (value.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    static bool IsMatch(AccelerateProjectDTO item) =>
        IsMatch(item.Name) || IsMatch(item.MatchDomainNames) || IsMatch(item.ListenDomainNames) ||
        IsMatch(item.ForwardDomainNames) || IsMatch(item.FakeServerName);

    static AccelerateProjectDTO? FilterProject(AccelerateProjectDTO item)
    {
        var hadChildren = item.Items is { Count: > 0 };
        List<AccelerateProjectDTO>? filteredChildren = null;
        if (hadChildren)
        {
            filteredChildren = new(item.Items!.Count);
            foreach (var child in item.Items)
            {
                var filtered = FilterProject(child);
                if (filtered != null)
                    filteredChildren.Add(filtered);
            }
        }

        var matched = IsMatch(item);
        if (!matched && (!hadChildren || filteredChildren!.Count == 0))
            return null;

        if (hadChildren)
            item.Items = filteredChildren;
        return item;
    }

    public static List<AccelerateProjectGroupDTO> Filter(IEnumerable<AccelerateProjectGroupDTO>? groups)
    {
        var result = new List<AccelerateProjectGroupDTO>();
        if (groups == null)
            return result;

        foreach (var group in groups)
        {
            if (group == null)
                continue;
            var filteredItems = new List<AccelerateProjectDTO>();
            if (group.Items != null)
            {
                foreach (var item in group.Items)
                {
                    if (item == null)
                        continue;
                    var filtered = FilterProject(item);
                    if (filtered != null)
                        filteredItems.Add(filtered);
                }
            }
            if (filteredItems.Count == 0)
                continue;
            group.Items = filteredItems;
            result.Add(group);
        }
        Patch(result);
        return result;
    }

    /// <summary>
    /// 在服务端规则基础上做两处修正：
    /// 1. github.dev 的规则把 SNI 伪装成 github.com，但 github.dev 上游（微软）对 SNI=github.com 返回
    ///    Kubernetes Ingress 默认证书，反代证书校验失败返回 502。改为按自身域名发送 SNI。
    /// 2. 追加规则里缺失的 codeload / gist raw / pkg-containers / ghcr.io 加速域名。
    /// </summary>
    static void Patch(List<AccelerateProjectGroupDTO> groups)
    {
        var existingDomains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            if (group.Items == null)
                continue;
            foreach (var item in group.Items)
                CollectDomains(item, existingDomains);
        }

        foreach (var group in groups)
        {
            if (group.Items == null)
                continue;
            foreach (var item in group.Items)
                PatchItem(item);
        }

        var missing = new List<AccelerateProjectDTO>();
        foreach (var (domain, id) in SupplementalDomains)
        {
            if (existingDomains.Contains(domain))
                continue;
            missing.Add(new AccelerateProjectDTO
            {
                Name = domain,
                Port = 443,
                MatchDomainNames = domain,
                ListenDomainNames = domain,
                ForwardDomainNames = string.Empty,
                FakeServerName = "@domain",
                ProxyType = ProxyType.Local,
                Checked = true,
                ThreeStateEnable = true,
                Id = Guid.Parse(id),
                Order = 900,
                Version = "1",
            });
        }
        if (missing.Count > 0)
        {
            groups.Add(new AccelerateProjectGroupDTO
            {
                Name = SupplementalGroupName,
                IconUrl = null,
                Order = 900,
                Items = missing,
                ThreeStateEnable = true,
                Checked = true,
            });
        }
    }

    static void CollectDomains(AccelerateProjectDTO item, HashSet<string> domains)
    {
        foreach (var domain in item.ListeningDomainNamesArray)
            if (!string.IsNullOrWhiteSpace(domain))
                domains.Add(domain.Trim());
        foreach (var domain in item.DomainNamesArray)
            if (!string.IsNullOrWhiteSpace(domain))
                domains.Add(domain.Trim());
        if (item.Items != null)
            foreach (var child in item.Items)
                CollectDomains(child, domains);
    }

    static void PatchItem(AccelerateProjectDTO item)
    {
        var isGithubDev = false;
        foreach (var domain in item.ListeningDomainNamesArray)
            if (string.Equals(domain.Trim(), "github.dev", StringComparison.OrdinalIgnoreCase))
                isGithubDev = true;
        foreach (var domain in item.DomainNamesArray)
            if (string.Equals(domain.Trim(), "github.dev", StringComparison.OrdinalIgnoreCase))
                isGithubDev = true;

        if (isGithubDev && !string.IsNullOrEmpty(item.FakeServerName) &&
            !string.Equals(item.FakeServerName, "@domain", StringComparison.OrdinalIgnoreCase))
        {
            // 不再伪装成 github.com，按实际域名发送 SNI，上游返回的 github.dev 证书才能通过校验。
            item.FakeServerName = "@domain";
        }

        if (item.Items != null)
            foreach (var child in item.Items)
                PatchItem(child);
    }
}

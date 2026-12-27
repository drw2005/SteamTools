using BD.WTTS.Models;

namespace BD.WTTS.Services;

/// <summary>
/// 仅保留 GitHub 相关的加速项目，过滤服务端下发以及本地缓存中的其他加速项目。
/// </summary>
internal static class GitHubAccelerateFilter
{
    static readonly string[] Keywords = ["github", "ghcr.io"];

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
        return result;
    }
}

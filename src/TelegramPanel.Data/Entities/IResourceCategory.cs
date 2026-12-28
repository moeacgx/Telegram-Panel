namespace TelegramPanel.Data.Entities;

/// <summary>账号分类、频道分组和群组分类共用的可编辑字段。</summary>
public interface IResourceCategory
{
    int Id { get; }
    string Name { get; set; }
    string? Description { get; set; }
}

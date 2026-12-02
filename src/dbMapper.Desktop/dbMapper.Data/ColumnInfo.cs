namespace dbMapper.Data;

public class ColumnInfo
{
	public string Name { get; set; } = string.Empty;


	public string DataType { get; set; } = string.Empty;


	public bool IsPrimaryKey { get; set; }

	public bool IsForeignKey { get; set; }

	public string? ReferencesTable { get; set; }

	public string? ReferencesColumn { get; set; }
}

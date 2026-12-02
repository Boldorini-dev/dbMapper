using System.Collections.Generic;

namespace dbMapper.Data;

public class TableInfo
{
	public string Name { get; set; } = string.Empty;


	public List<ColumnInfo> Columns { get; set; } = new List<ColumnInfo>();


	public List<ForeignKeyInfo> ForeignKeys { get; set; } = new List<ForeignKeyInfo>();

}

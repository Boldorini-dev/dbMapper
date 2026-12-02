using System.Collections.Generic;
using System.Text;
using dbMapper.Data;

namespace dbMapper.Services;

public class PlantUmlGenerator
{
	public string Generate(List<TableInfo> tables)
	{
		StringBuilder stringBuilder = new StringBuilder();
		stringBuilder.AppendLine("@startuml");
		foreach (TableInfo table in tables)
		{
			StringBuilder stringBuilder2 = stringBuilder;
			StringBuilder stringBuilder3 = stringBuilder2;
			StringBuilder.AppendInterpolatedStringHandler handler = new StringBuilder.AppendInterpolatedStringHandler(8, 1, stringBuilder2);
			handler.AppendLiteral("class ");
			handler.AppendFormatted(table.Name);
			handler.AppendLiteral(" {");
			stringBuilder3.AppendLine(ref handler);
			foreach (ColumnInfo column in table.Columns)
			{
				stringBuilder2 = stringBuilder;
				StringBuilder stringBuilder4 = stringBuilder2;
				handler = new StringBuilder.AppendInterpolatedStringHandler(5, 2, stringBuilder2);
				handler.AppendLiteral("  ");
				handler.AppendFormatted(column.Name);
				handler.AppendLiteral(" : ");
				handler.AppendFormatted(column.DataType);
				stringBuilder4.AppendLine(ref handler);
			}
			stringBuilder.AppendLine("}");
		}
		stringBuilder.AppendLine("@enduml");
		return stringBuilder.ToString();
	}
}

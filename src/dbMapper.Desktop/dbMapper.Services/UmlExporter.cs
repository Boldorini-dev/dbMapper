using System.IO;

namespace dbMapper.Services;

public class UmlExporter
{
	public void SaveToFile(string umlCode, string path)
	{
		File.WriteAllText(path, umlCode);
	}
}

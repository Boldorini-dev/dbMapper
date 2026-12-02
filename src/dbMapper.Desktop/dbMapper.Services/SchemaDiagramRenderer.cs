using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using dbMapper.Data;

namespace dbMapper.Services;

public class SchemaDiagramRenderer
{
	public byte[] RenderToPng(List<TableInfo> tables)
	{
		//IL_00d3: Unknown result type (might be due to invalid IL or missing references)
		//IL_0175: Unknown result type (might be due to invalid IL or missing references)
		//IL_01bd: Unknown result type (might be due to invalid IL or missing references)
		double num = 20.0;
		foreach (TableInfo table in tables)
		{
			int num2 = Math.Max(table.Columns.Count, 1);
			num += 34.0 + (double)num2 * 22.0 + 16.0;
		}
		num += 20.0;
		int num3 = (int)Math.Ceiling(340.0);
		int num4 = (int)Math.Ceiling(Math.Max(200.0, num));
		DrawingVisual drawingVisual = new DrawingVisual();
		using (DrawingContext drawingContext = drawingVisual.RenderOpen())
		{
			drawingContext.DrawRectangle(new SolidColorBrush(Color.FromRgb(11, 18, 32)), null, new Rect(0.0, 0.0, (double)num3, (double)num4));
			double num5 = 20.0;
			foreach (TableInfo table2 in tables)
			{
				int num6 = Math.Max(table2.Columns.Count, 1);
				double num7 = 34.0 + (double)num6 * 22.0;
				double num8 = 20.0;
				drawingContext.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(17, 24, 39)), new Pen(new SolidColorBrush(Color.FromRgb(55, 65, 81)), 1.0), new Rect(num8, num5, 300.0, num7), 8.0, 8.0);
				drawingContext.DrawRectangle(new SolidColorBrush(Color.FromRgb(37, 99, 235)), null, new Rect(num8, num5, 300.0, 34.0));
				DrawText(drawingContext, table2.Name, 14.0, Brushes.White, num8 + 10.0, num5 + 8.0, FontWeights.SemiBold);
				if (table2.Columns.Count == 0)
				{
					DrawText(drawingContext, "(sem colunas)", 12.0, new SolidColorBrush(Color.FromRgb(156, 163, 175)), num8 + 10.0, num5 + 34.0 + 4.0, FontWeights.Normal);
				}
				else
				{
					double num9 = num5 + 34.0 + 3.0;
					foreach (ColumnInfo column in table2.Columns)
					{
						DrawText(drawingContext, column.Name + " : " + column.DataType, 12.0, new SolidColorBrush(Color.FromRgb(229, 231, 235)), num8 + 10.0, num9, FontWeights.Normal);
						num9 += 22.0;
					}
				}
				num5 += num7 + 16.0;
			}
		}
		RenderTargetBitmap renderTargetBitmap = new RenderTargetBitmap(num3, num4, 96.0, 96.0, PixelFormats.Pbgra32);
		renderTargetBitmap.Render(drawingVisual);
		PngBitmapEncoder pngBitmapEncoder = new PngBitmapEncoder();
		pngBitmapEncoder.Frames.Add(BitmapFrame.Create(renderTargetBitmap));
		using MemoryStream memoryStream = new MemoryStream();
		pngBitmapEncoder.Save(memoryStream);
		return memoryStream.ToArray();
	}

	private static void DrawText(DrawingContext dc, string text, double fontSize, Brush brush, double x, double y, FontWeight fontWeight)
	{
		//IL_0039: Unknown result type (might be due to invalid IL or missing references)
		FormattedText formattedText = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, fontWeight, FontStretches.Normal), fontSize, brush, 1.0);
		dc.DrawText(formattedText, new Point(x, y));
	}
}

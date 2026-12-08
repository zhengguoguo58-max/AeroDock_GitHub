using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;

namespace GlassDock;

public partial class MainWindow
{
    // ----------------------------------------------------------
    // 端口：启动位置（距底边高度 + 水平偏移，存在 Settings.json）
    // ----------------------------------------------------------

    private double dockStartupBottomOffset = 0.0;

    private double dockStartupOffsetX = 0.0;

    public double SettingsCenter_StartupBottomOffset
    {
        get { return dockStartupBottomOffset; }
    }

    public double SettingsCenter_StartupOffsetX
    {
        get { return dockStartupOffsetX; }
    }

    private void LoadStartupPositionFromStore()
    {
        dockStartupBottomOffset = 0.0;
        dockStartupOffsetX = 0.0;

        try
        {
            Dictionary<string, double> data =
                ReadDockSettingsRaw();

            double value;

            if(data.TryGetValue("startupBottomOffset", out value) &&
               !double.IsNaN(value) &&
               !double.IsInfinity(value))
            {
                dockStartupBottomOffset = Math.Max(0.0, value);
            }

            if(data.TryGetValue("startupOffsetX", out value) &&
               !double.IsNaN(value) &&
               !double.IsInfinity(value))
            {
                dockStartupOffsetX = value;
            }
        }
        catch(Exception ex)
        {
            Debug.WriteLine("读取 Dock 启动位置失败: " + ex.Message);
        }
    }

    private void ApplyStartupDockPosition()
    {
        Rect workArea =
            SystemParameters.WorkArea;

        double targetLeft =
            workArea.Left
            + (workArea.Width - Width) / 2.0
            + dockStartupOffsetX;

        double targetTop =
            workArea.Bottom
            - Height
            - dockStartupBottomOffset;

        double maxLeft =
            Math.Max(workArea.Left, workArea.Right - Width);

        double maxTop =
            Math.Max(workArea.Top, workArea.Bottom - Height);

        Left = Math.Max(workArea.Left, Math.Min(targetLeft, maxLeft));
        Top = Math.Max(workArea.Top, Math.Min(targetTop, maxTop));
    }

    public void SettingsCenter_ApplyStartupPosition(
        double bottomOffset,
        double offsetX)
    {
        if(double.IsNaN(bottomOffset) || double.IsInfinity(bottomOffset))
            bottomOffset = 0.0;

        if(double.IsNaN(offsetX) || double.IsInfinity(offsetX))
            offsetX = 0.0;

        dockStartupBottomOffset = Math.Max(0.0, bottomOffset);
        dockStartupOffsetX = offsetX;

        ApplyStartupDockPosition();
    }

    public void SettingsCenter_CaptureCurrentPosition(
        out double bottomOffset,
        out double offsetX)
    {
        Rect workArea =
            SystemParameters.WorkArea;

        double currentBottom =
            Top + Height;

        bottomOffset =
            Math.Round(Math.Max(0.0, workArea.Bottom - currentBottom));

        double workCenterX =
            workArea.Left + workArea.Width / 2.0;

        double dockCenterX =
            Left + Width / 2.0;

        offsetX =
            Math.Round(dockCenterX - workCenterX);

        dockStartupBottomOffset = bottomOffset;
        dockStartupOffsetX = offsetX;
    }
}

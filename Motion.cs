using System;
using System.Windows.Media.Animation;

namespace K_launcher;

/// <summary>
/// F21 统一动效规范：时长档位 + Fluent 风格贝塞尔缓动。
/// 所有新动效一律引用这里；旧动效（交叉淡化/侧栏/呼吸灯）逐步迁移。
/// </summary>
internal static class Motion
{
    /// <summary>150ms：悬停、微交互。</summary>
    public static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(150);
    /// <summary>250ms：常规过渡。</summary>
    public static readonly TimeSpan Normal = TimeSpan.FromMilliseconds(250);
    /// <summary>400ms：入场/淡出。</summary>
    public static readonly TimeSpan Slow = TimeSpan.FromMilliseconds(400);
    /// <summary>650ms：环境级（背景交叉淡化）。</summary>
    public static readonly TimeSpan Ambient = TimeSpan.FromMilliseconds(650);
    /// <summary>2s：呼吸循环。</summary>
    public static readonly TimeSpan Breath = TimeSpan.FromSeconds(2);

    /// <summary>Fluent 标准缓动 cubic-bezier(0.33, 0, 0.67, 1)。</summary>
    public static IEasingFunction Fluent => new CubicBezierEase(0.33, 0.0, 0.67, 1.0);

    /// <summary>Fluent 入场缓动 cubic-bezier(0.1, 0.9, 0.2, 1)（减速进场）。</summary>
    public static IEasingFunction Entrance => new CubicBezierEase(0.1, 0.9, 0.2, 1.0);

    /// <summary>三次贝塞尔缓动（控制点 (0,0)-(x1,y1)-(x2,y2)-(1,1)，牛顿迭代按 x 求 y）。</summary>
    private sealed class CubicBezierEase : IEasingFunction
    {
        private readonly double _x1, _y1, _x2, _y2;
        public CubicBezierEase(double x1, double y1, double x2, double y2)
        {
            _x1 = x1; _y1 = y1; _x2 = x2; _y2 = y2;
        }

        public double Ease(double t)
        {
            if (t <= 0) return 0;
            if (t >= 1) return 1;
            double u = t;
            for (int i = 0; i < 8; i++)
            {
                double bx = B(_x1, _x2, u) - t;
                if (Math.Abs(bx) < 1e-6) break;
                double dbx = DB(_x1, _x2, u);
                if (Math.Abs(dbx) < 1e-6) break;
                u -= bx / dbx;
            }
            return B(_y1, _y2, u);
        }

        private static double B(double a1, double a2, double u)
        {
            double v = 1 - u;
            return 3 * v * v * u * a1 + 3 * v * u * u * a2 + u * u * u;
        }

        private static double DB(double a1, double a2, double u)
        {
            double v = 1 - u;
            return 3 * v * v * a1 + 6 * v * u * (a2 - a1) + 3 * u * u * (1 - a2);
        }
    }
}

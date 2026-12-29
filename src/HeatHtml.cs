using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace TimberbornCityHeatMap
{
    // Self-contained HTML pages (no network) drawing chosen layers of a HeatGrid on a canvas, log colour scale.
    public static class HeatHtml
    {
        public static readonly (string Name, int[] Layers)[] Pages =
        {
            ("movement", new[] { HeatGrid.WalkSeconds, HeatGrid.ZiplineSeconds, HeatGrid.WalkMetres, HeatGrid.ZiplineMetres, HeatGrid.TubeSeconds, HeatGrid.TubeMetres }),
            ("tasks", Enumerable.Range(HeatGrid.FirstGroup, TaskGroups.Count).ToArray()),
        };

        public static string Build(HeatGrid grid, string title, int[] layers)
        {
            var named = new List<(string, float[])>();
            foreach (var layer in layers)
            {
                var values = new float[grid.Width * grid.Height];
                for (var i = 0; i < values.Length; i++) values[i] = grid.Get(layer, i);
                named.Add((HeatGrid.LayerName(layer), values));
            }
            // The movement page also gets the flow arrows of the big map (all traffic).
            var flow = Array.IndexOf(layers, HeatGrid.WalkSeconds) >= 0 ? BigMapModel.FlowMarks(grid, FlowBlock, FlowCount) : null;
            return Build(grid.Width, grid.Height, title, named, Note, flow);
        }

        // Coverage page: "coverage" (ranges and missed targets on one scale) and "targets_outside_range" (count per tile).
        public static string BuildCoverage(CoverageResult r, string title)
        {
            if (r.Travel) return BuildTravel(r, title);
            // "coverage": range tiles 1 (blue end of the scale), targets outside every range 100 + count (red end).
            var coverage = new float[r.Width * r.Height];
            var outside = new float[r.Width * r.Height];
            foreach (var t in r.Covered) coverage[t.Y * r.Width + t.X] = 1f;
            foreach (var t in r.Uncovered) outside[t.Y * r.Width + t.X] += 1f;
            for (var i = 0; i < outside.Length; i++) if (outside[i] > 0) coverage[i] = 100f + outside[i];
            var note = string.Format(CultureInfo.InvariantCulture, "{0}: {1} buildings{2}, {3} targets, {4} outside every range{5}. Blue: inside a range; red: targets outside every range. North is up.",
                r.TypeName, r.Buildings, r.WhatIf ? ", what-if radius " + r.Radius : string.Empty, r.Targets.Count, r.Uncovered.Count,
                r.Capped ? " (tile cap reached)" : string.Empty);
            return Build(r.Width, r.Height, title, new List<(string, float[])> { ("coverage", coverage), ("targets_outside_range", outside) }, Escape(note));
        }

        // Travel page: "travel_heat" (0..1 per target: near blue, beyond the comfortable distance red), "walk_m"
        // (metres to the nearest building) and "beyond_comfortable" (count per tile, no path included).
        private static string BuildTravel(CoverageResult r, string title)
        {
            var heat = new float[r.Width * r.Height];
            var metres = new float[r.Width * r.Height];
            var far = new float[r.Width * r.Height];
            for (var k = 0; k < r.Targets.Count; k++)
            {
                var i = r.Targets[k].Y * r.Width + r.Targets[k].X;
                // log page scale: 1 + 99 * heat keeps 0..1 ordered and spreads it over the colours
                heat[i] = Math.Max(heat[i], 1f + 99f * r.TargetHeat[k]);
                var d = r.Distances[k];
                metres[i] = Math.Max(metres[i], float.IsNaN(d) ? Coverage.UnreachableValue : d);
                if (float.IsNaN(d) || d > r.Comfortable) far[i] += 1f;
            }
            var note = string.Format(CultureInfo.InvariantCulture,
                "{0}: walking distance from {1} buildings to {2} targets; {3} beyond {4:0} m, {5} without a path. Blue near, red beyond the comfortable distance. North is up.",
                r.TypeName, r.Buildings, r.Targets.Count, r.Uncovered.Count, r.Comfortable, r.Unreachable);
            return Build(r.Width, r.Height, title, new List<(string, float[])> { ("travel_heat", heat), ("walk_m", metres), ("beyond_comfortable", far) }, Escape(note));
        }

        private const string Note = "Blue (low) to red (high), log scale against the busiest cell of the layer; empty tiles stay white. North is up (map y grows upward).";

        public const int FlowBlock = 6, FlowCount = 150;

        public static string Build(int width, int height, string title, IList<(string Name, float[] Values)> layers, string note, IList<FlowMark> flow = null)
        {
            var data = new StringBuilder("{\"w\":").Append(width).Append(",\"h\":").Append(height).Append(",\"layers\":{");
            for (var n = 0; n < layers.Count; n++)
            {
                if (n > 0) data.Append(',');
                data.Append('"').Append(layers[n].Name).Append("\":[");
                var first = true;
                var values = layers[n].Values;
                for (var i = 0; i < values.Length; i++)
                {
                    var v = values[i];
                    if (v == 0f) continue;
                    if (!first) data.Append(',');
                    first = false;
                    data.Append(i).Append(',').Append(v.ToString("0.###", CultureInfo.InvariantCulture));
                }
                data.Append(']');
            }
            data.Append("}}");
            var marks = new StringBuilder("[");
            for (var k = 0; flow != null && k < flow.Count; k++)
            {
                var m = flow[k];
                if (k > 0) marks.Append(',');
                marks.Append('[').Append(m.X.ToString("0.##", CultureInfo.InvariantCulture)).Append(',').Append(m.Y.ToString("0.##", CultureInfo.InvariantCulture))
                    .Append(',').Append(m.Angle.ToString("0.###", CultureInfo.InvariantCulture)).Append(',').Append(m.TwoWay ? 1 : 0)
                    .Append(',').Append(m.Strength.ToString("0.##", CultureInfo.InvariantCulture)).Append(']');
            }
            marks.Append(']');
            return Page.Replace("/*FLOW*/", marks.ToString()).Replace("/*TITLE*/", Escape(title)).Replace("/*NOTE*/", note).Replace("/*DATA*/", data.ToString())
                .Replace("/*STOPS*/", StopsJson()).Replace("/*GRADIENT*/", Gradient());
        }

        // HeatView.Stops as [[r,g,b],...] in 0..255 and as a CSS gradient for the legend, so pages match the game.
        private static string StopsJson()
        {
            var sb = new StringBuilder("[");
            for (var k = 0; k < HeatView.Stops.Length; k++)
            {
                if (k > 0) sb.Append(',');
                sb.Append('[').Append(Byte(HeatView.Stops[k][0])).Append(',').Append(Byte(HeatView.Stops[k][1])).Append(',').Append(Byte(HeatView.Stops[k][2])).Append(']');
            }
            return sb.Append(']').ToString();
        }

        private static string Gradient()
        {
            var parts = new List<string>();
            foreach (var c in HeatView.Stops) parts.Add("rgb(" + Byte(c[0]) + "," + Byte(c[1]) + "," + Byte(c[2]) + ")");
            return "linear-gradient(90deg," + string.Join(",", parts) + ")";
        }

        private static int Byte(float v) => (int)Math.Round(v * 255);

        private static string Escape(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

        private const string Page = @"<!DOCTYPE html><html lang=""en""><head><meta charset=""utf-8""><meta name=""viewport"" content=""width=device-width,initial-scale=1""><title>/*TITLE*/</title>
<style>body{font:14px system-ui,sans-serif;margin:16px;background:#fafaf7;color:#222}canvas{border:1px solid #ccc;image-rendering:pixelated;width:100%;height:auto;max-width:768px}select{font-size:16px;min-height:44px}.lg{display:flex;align-items:center;gap:8px;margin:8px 0;max-width:768px}.lg i{flex:1;height:12px;border-radius:6px;background:/*GRADIENT*/}</style></head>
<body><h1>/*TITLE*/</h1><label>Layer <select id=""l""></select></label> <span id=""s""></span> <label id=""fl""><input type=""checkbox"" id=""f"" checked> Flow arrows</label><div class=""lg""><span>low</span><i></i><span>high</span></div><canvas id=""c""></canvas>
<p>/*NOTE*/</p>
<script>const D=/*DATA*/,P=/*STOPS*/,F=/*FLOW*/;
function col(f){const x=f*(P.length-1),k=Math.min(P.length-2,Math.floor(x)),t=x-k,a=P[k],b=P[k+1];return `rgb(${a.map((v,i)=>Math.round(v+(b[i]-v)*t)).join()})`}const S=Math.max(1,Math.floor(768/Math.max(D.w,D.h))),c=document.getElementById('c'),g=c.getContext('2d'),l=document.getElementById('l');
c.width=D.w*S;c.height=D.h*S;for(const k of Object.keys(D.layers))l.add(new Option(k,k));
function draw(){const a=D.layers[l.value];g.fillStyle='#fff';g.fillRect(0,0,c.width,c.height);let mx=0,sum=0;for(let n=1;n<a.length;n+=2){mx=Math.max(mx,a[n]);sum+=a[n]}
const L=Math.log1p(mx||1);for(let n=0;n<a.length;n+=2){const i=a[n],f=Math.log1p(a[n+1])/L,x=i%D.w,y=Math.floor(i/D.w);g.fillStyle=col(f);g.fillRect(x*S,(D.h-1-y)*S,S,S)}
document.getElementById('s').textContent=`${a.length/2} cells, total ${sum.toFixed(1)}, max ${mx.toFixed(1)}`;if(f.checked)arrows()}
const f=document.getElementById('f');if(!F.length)document.getElementById('fl').hidden=true;
function arrows(){g.lineCap='round';for(const [x,y,an,two,st] of F){const cx=x*S,cy=(D.h-y)*S,L=3*S*(0.4+0.6*st),dx=Math.cos(an)*L,dy=-Math.sin(an)*L;for(const [w,cl] of [[4,'#000'],[2,'#fff']]){g.lineWidth=w;g.strokeStyle=cl;g.beginPath();g.moveTo(cx-dx,cy-dy);g.lineTo(cx+dx,cy+dy);head(cx+dx,cy+dy,dx,dy);if(two)head(cx-dx,cy-dy,-dx,-dy);g.stroke()}}}
function head(x,y,dx,dy){const n=Math.hypot(dx,dy)||1,ux=dx/n,uy=dy/n,h=Math.max(3,S*1.2);g.moveTo(x,y);g.lineTo(x-ux*h-uy*h*0.6,y-uy*h+ux*h*0.6);g.moveTo(x,y);g.lineTo(x-ux*h+uy*h*0.6,y-uy*h-ux*h*0.6)}
l.onchange=draw;f.onchange=draw;draw();</script></body></html>";
    }
}

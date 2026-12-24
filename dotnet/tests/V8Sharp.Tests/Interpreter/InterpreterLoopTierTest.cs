// V8Sharp only: frames that start in the precompiled copy of the dispatch loop
// and move to the optimized one (InterpreterLoopTier). The expected output is
// the oracle's (V8 14.7).
using V8Sharp.Codegen;
using V8Sharp.Interpreter;

namespace V8Sharp.Tests.Interpreter;

public class InterpreterLoopTierTest : TestWithContext
{
    public InterpreterLoopTierTest()
    {
        // Stay in the interpreter.
        i_isolate.Flags.sparkplug = false;
        i_isolate.Flags.maglev = false;
    }

    string Run(string source) => ObjectOps.ToString(i_isolate, Compiler.CompileAndRun(i_isolate, source)).ToString();

    [Fact]
    public void StartupLoopMatchesV8()
    {
        InterpreterLoopTier.SetReadyForTesting(false);
        try { Assert.Equal(Expected, Run(Source + "\nout.join();")); }
        finally { InterpreterLoopTier.SetReadyForTesting(true); }
    }

    [Fact]
    public void SwitchingLoopsMatchesV8()
    {
        bool stop = false;
        var toggler = new Thread(() =>
        {
            for (bool ready = false; !Volatile.Read(ref stop); ready = !ready)
            {
                InterpreterLoopTier.SetReadyForTesting(ready);
                Thread.SpinWait(200);
            }
        });
        toggler.Start();
        try
        {
            // (In a function: a script cannot declare its classes twice.)
            for (int i = 0; i < 20; i++) Assert.Equal(Expected, Run("(function () {" + Source + "\nreturn out.join(); })();"));
        }
        finally
        {
            Volatile.Write(ref stop, true);
            toggler.Join();
            InterpreterLoopTier.SetReadyForTesting(true);
        }
    }

    const string Expected = "97005,94977,89777,97277,93581,98673,97993,96757,90269,100209,99186,101550,103582,103458,93722,96726,101678,92514,97266,101982,99086,94962,92522,97942,90558,95538,92914,93550,94590,95298,96474,98550,101422,97154,99570,100670,95566,104882,96714,103158";

    const string Source = """
            var out = [];
            function P(x, y) { this.x = x; this.y = y; }
            class A { constructor(n) { this.n = n; } get twice() { return this.n * 2; } }
            class B extends A { constructor(n) { super(n); this.m = n + 1; } }
            function fib(n) { return n < 2 ? n : fib(n - 1) + fib(n - 2); }
            function* gen(n) { for (var i = 0; i < n; i++) { try { yield i; } finally { out.length; } } return 'end'; }
            function thrower(n) { if (n == 0) throw new Error('deep'); return thrower(n - 1) + 1; }
            function wide(k) { var w0 = 0; var w1 = 1; var w2 = 2; var w3 = 3; var w4 = 4; var w5 = 5; var w6 = 6; var w7 = 7; var w8 = 8; var w9 = 9; var w10 = 10; var w11 = 11; var w12 = 12; var w13 = 13; var w14 = 14; var w15 = 15; var w16 = 16; var w17 = 17; var w18 = 18; var w19 = 19; var w20 = 20; var w21 = 21; var w22 = 22; var w23 = 23; var w24 = 24; var w25 = 25; var w26 = 26; var w27 = 27; var w28 = 28; var w29 = 29; var w30 = 30; var w31 = 31; var w32 = 32; var w33 = 33; var w34 = 34; var w35 = 35; var w36 = 36; var w37 = 37; var w38 = 38; var w39 = 39; var w40 = 40; var w41 = 41; var w42 = 42; var w43 = 43; var w44 = 44; var w45 = 45; var w46 = 46; var w47 = 47; var w48 = 48; var w49 = 49; var w50 = 50; var w51 = 51; var w52 = 52; var w53 = 53; var w54 = 54; var w55 = 55; var w56 = 56; var w57 = 57; var w58 = 58; var w59 = 59; var w60 = 60; var w61 = 61; var w62 = 62; var w63 = 63; var w64 = 64; var w65 = 65; var w66 = 66; var w67 = 67; var w68 = 68; var w69 = 69; var w70 = 70; var w71 = 71; var w72 = 72; var w73 = 73; var w74 = 74; var w75 = 75; var w76 = 76; var w77 = 77; var w78 = 78; var w79 = 79; var w80 = 80; var w81 = 81; var w82 = 82; var w83 = 83; var w84 = 84; var w85 = 85; var w86 = 86; var w87 = 87; var w88 = 88; var w89 = 89; var w90 = 90; var w91 = 91; var w92 = 92; var w93 = 93; var w94 = 94; var w95 = 95; var w96 = 96; var w97 = 97; var w98 = 98; var w99 = 99; var w100 = 100; var w101 = 101; var w102 = 102; var w103 = 103; var w104 = 104; var w105 = 105; var w106 = 106; var w107 = 107; var w108 = 108; var w109 = 109; var w110 = 110; var w111 = 111; var w112 = 112; var w113 = 113; var w114 = 114; var w115 = 115; var w116 = 116; var w117 = 117; var w118 = 118; var w119 = 119; var w120 = 120; var w121 = 121; var w122 = 122; var w123 = 123; var w124 = 124; var w125 = 125; var w126 = 126; var w127 = 127; var w128 = 128; var w129 = 129; var w130 = 130; var w131 = 131; var w132 = 132; var w133 = 133; var w134 = 134; var w135 = 135; var w136 = 136; var w137 = 137; var w138 = 138; var w139 = 139; var w140 = 140; var w141 = 141; var w142 = 142; var w143 = 143; var w144 = 144; var w145 = 145; var w146 = 146; var w147 = 147; var w148 = 148; var w149 = 149; var w150 = 150; var w151 = 151; var w152 = 152; var w153 = 153; var w154 = 154; var w155 = 155; var w156 = 156; var w157 = 157; var w158 = 158; var w159 = 159; var w160 = 160; var w161 = 161; var w162 = 162; var w163 = 163; var w164 = 164; var w165 = 165; var w166 = 166; var w167 = 167; var w168 = 168; var w169 = 169; var w170 = 170; var w171 = 171; var w172 = 172; var w173 = 173; var w174 = 174; var w175 = 175; var w176 = 176; var w177 = 177; var w178 = 178; var w179 = 179; var w180 = 180; var w181 = 181; var w182 = 182; var w183 = 183; var w184 = 184; var w185 = 185; var w186 = 186; var w187 = 187; var w188 = 188; var w189 = 189; var w190 = 190; var w191 = 191; var w192 = 192; var w193 = 193; var w194 = 194; var w195 = 195; var w196 = 196; var w197 = 197; var w198 = 198; var w199 = 199; var w200 = 200; var w201 = 201; var w202 = 202; var w203 = 203; var w204 = 204; var w205 = 205; var w206 = 206; var w207 = 207; var w208 = 208; var w209 = 209; var w210 = 210; var w211 = 211; var w212 = 212; var w213 = 213; var w214 = 214; var w215 = 215; var w216 = 216; var w217 = 217; var w218 = 218; var w219 = 219; var w220 = 220; var w221 = 221; var w222 = 222; var w223 = 223; var w224 = 224; var w225 = 225; var w226 = 226; var w227 = 227; var w228 = 228; var w229 = 229; var w230 = 230; var w231 = 231; var w232 = 232; var w233 = 233; var w234 = 234; var w235 = 235; var w236 = 236; var w237 = 237; var w238 = 238; var w239 = 239; var w240 = 240; var w241 = 241; var w242 = 242; var w243 = 243; var w244 = 244; var w245 = 245; var w246 = 246; var w247 = 247; var w248 = 248; var w249 = 249; var w250 = 250; var w251 = 251; var w252 = 252; var w253 = 253; var w254 = 254; var w255 = 255; var w256 = 256; var w257 = 257; var w258 = 258; var w259 = 259; var w260 = 260; var w261 = 261; var w262 = 262; var w263 = 263; var w264 = 264; var w265 = 265; var w266 = 266; var w267 = 267; var w268 = 268; var w269 = 269; var w270 = 270; var w271 = 271; var w272 = 272; var w273 = 273; var w274 = 274; var w275 = 275; var w276 = 276; var w277 = 277; var w278 = 278; var w279 = 279; var w280 = 280; var w281 = 281; var w282 = 282; var w283 = 283; var w284 = 284; var w285 = 285; var w286 = 286; var w287 = 287; var w288 = 288; var w289 = 289; var w290 = 290; var w291 = 291; var w292 = 292; var w293 = 293; var w294 = 294; var w295 = 295; var w296 = 296; var w297 = 297; var w298 = 298; var w299 = 299;
              var s = 0; for (var i = 0; i < 50; i++) { s += w299 + w1 * i; w298 += k; if (i % 7 == 3) continue; s ^= w298; } return s; }
            for (var round = 0; round < 40; round++) {
              var s = 0, o;
              for (var i = 0; i < 200; i++) { o = new P(i, new B(i)); s += o.x + o.y.m + o.y.twice; }
              for (var v of gen(20)) s += v;
              for (var k in { a: 1, b: 2, c: 3 }) s += k.charCodeAt(0);
              for (var i = 0; i < 10; i++) try { thrower(i); } catch (e) { s += e.message.length; } finally { s++; }
              s += [3, 1, 2].map(x => x * round).sort((a, b) => a - b).reduce((a, b) => a * 3 + b, 0);
              s += fib(10) + wide(round) + (function () { return arguments.length; }).apply(null, [1, 2, 3]) + `${{ toString() { return round; } }}`.length;
              s += eval('var q = 0; for (var j = 0; j < 30; j++) q += j; q');
              out.push(s);
            }
            """;
}

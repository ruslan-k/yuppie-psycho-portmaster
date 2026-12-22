using System;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace YuppiePatcher
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            string monoGamePath = null;
            string gamePath = null;
            string audioDllPath = null;
            string anyCpuPath = null;

            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--monogame" && i + 1 < args.Length)
                    monoGamePath = args[++i];
                else if (args[i] == "--game" && i + 1 < args.Length)
                    gamePath = args[++i];
                else if (args[i] == "--audio" && i + 1 < args.Length)
                    audioDllPath = args[++i];
                else if (args[i] == "--anycpu" && i + 1 < args.Length)
                    anyCpuPath = args[++i];
            }

            if (string.IsNullOrEmpty(monoGamePath) && string.IsNullOrEmpty(gamePath) && string.IsNullOrEmpty(anyCpuPath))
            {
                Console.Error.WriteLine("Usage: YuppiePatcher [--monogame MonoGame.Framework.dll] [--game game.dll --audio YuppieAudio.dll] [--anycpu Steamworks.NET.dll]");
                return 1;
            }

            try
            {
                if (!string.IsNullOrEmpty(monoGamePath))
                    PatchMonoGame(monoGamePath);

                if (!string.IsNullOrEmpty(gamePath))
                {
                    if (string.IsNullOrEmpty(audioDllPath))
                    {
                        Console.Error.WriteLine("--game requires --audio <path/to/YuppieAudio.dll>");
                        return 1;
                    }
                    PatchGame(gamePath, audioDllPath);
                }

                if (!string.IsNullOrEmpty(anyCpuPath))
                    ConvertToAnyCpu(anyCpuPath);

                Console.WriteLine("[YuppiePatcher] All patches applied successfully.");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[YuppiePatcher] ERROR: {ex}");
                return 1;
            }
        }

        private static void SaveAssemblyInPlace(AssemblyDefinition asm, string path)
        {
            string tmp = path + ".patched.tmp";
            asm.Write(tmp);
            asm.Dispose();
            File.Move(tmp, path, overwrite: true);
        }

        private static void PatchMonoGame(string mgPath)
        {
            Console.WriteLine($"[YuppiePatcher] Patching MonoGame: {mgPath}");
            var resolver = new DefaultAssemblyResolver();
            resolver.AddSearchDirectory(Path.GetDirectoryName(Path.GetFullPath(mgPath)));

            var rp = new ReaderParameters { AssemblyResolver = resolver, ReadWrite = false };
            var asm = AssemblyDefinition.ReadAssembly(mgPath, rp);
            var mod = asm.MainModule;

            var glType = mod.GetTypes().First(t => t.FullName == "MonoGame.OpenGL.GL");
            if (glType.Methods.Any(m => m.Name == "YuppieUseGles"))
            {
                Console.WriteLine("[YuppiePatcher] MonoGame.Framework.dll already patched; skipping.");
                asm.Dispose();
                return;
            }

            // Import BCL helpers
            var getEnvVar = mod.ImportReference(typeof(Environment).GetMethod("GetEnvironmentVariable", new[] { typeof(string) }));
            var strIsNullOrEmpty = mod.ImportReference(typeof(string).GetMethod("IsNullOrEmpty", new[] { typeof(string) }));
            var strOpEq = mod.ImportReference(typeof(string).GetMethod("op_Equality", new[] { typeof(string), typeof(string) }));
            var strGetLength = mod.ImportReference(typeof(string).GetProperty("Length").GetGetMethod());
            var strGetChars = mod.ImportReference(typeof(string).GetProperty("Chars").GetGetMethod());

            // Helper 1: static bool GL.YuppieUseGles()
            // Returns true when MONOGAME_GLES is set and not "0".
            var useGles = new MethodDefinition(
                "YuppieUseGles",
                MethodAttributes.Assembly | MethodAttributes.Static,
                mod.TypeSystem.Boolean);
            {
                var vVar = new VariableDefinition(mod.TypeSystem.String);
                useGles.Body.Variables.Add(vVar);
                useGles.Body.InitLocals = true;
                var il = useGles.Body.GetILProcessor();
                var retFalse = il.Create(OpCodes.Ldc_I4_0);
                il.Append(il.Create(OpCodes.Ldstr, "MONOGAME_GLES"));
                il.Append(il.Create(OpCodes.Call, getEnvVar));
                il.Append(il.Create(OpCodes.Stloc, vVar));
                il.Append(il.Create(OpCodes.Ldloc, vVar));
                il.Append(il.Create(OpCodes.Call, strIsNullOrEmpty));
                il.Append(il.Create(OpCodes.Brtrue, retFalse));
                il.Append(il.Create(OpCodes.Ldloc, vVar));
                il.Append(il.Create(OpCodes.Ldstr, "0"));
                il.Append(il.Create(OpCodes.Call, strOpEq));
                il.Append(il.Create(OpCodes.Brtrue, retFalse));
                il.Append(il.Create(OpCodes.Ldc_I4_1));
                il.Append(il.Create(OpCodes.Ret));
                il.Append(retFalse);
                il.Append(il.Create(OpCodes.Ret));
            }
            glType.Methods.Add(useGles);

            // Helper 2: static int GL.YuppieGetGlesMajor()
            // Returns 2 if MONOGAME_GLES == "2", else 3 (GLES 3.0).
            var getGlesMajor = new MethodDefinition(
                "YuppieGetGlesMajor",
                MethodAttributes.Assembly | MethodAttributes.Static,
                mod.TypeSystem.Int32);
            {
                var il = getGlesMajor.Body.GetILProcessor();
                var retThree = il.Create(OpCodes.Ldc_I4_3);
                il.Append(il.Create(OpCodes.Ldstr, "MONOGAME_GLES"));
                il.Append(il.Create(OpCodes.Call, getEnvVar));
                il.Append(il.Create(OpCodes.Ldstr, "2"));
                il.Append(il.Create(OpCodes.Call, strOpEq));
                il.Append(il.Create(OpCodes.Brfalse, retThree));
                il.Append(il.Create(OpCodes.Ldc_I4_2));
                il.Append(il.Create(OpCodes.Ret));
                il.Append(retThree);
                il.Append(il.Create(OpCodes.Ret));
            }
            glType.Methods.Add(getGlesMajor);

            // Helper 3: static int GL.YuppieParseVersionPart(string ver, int part)
            // Scans ver for the first "<digit>.<digit>" sequence (handles both "2.1 ..." and "OpenGL ES 3.2 ...").
            var parseVerPart = new MethodDefinition(
                "YuppieParseVersionPart",
                MethodAttributes.Assembly | MethodAttributes.Static,
                mod.TypeSystem.Int32);
            parseVerPart.Parameters.Add(new ParameterDefinition("ver", ParameterAttributes.None, mod.TypeSystem.String));
            parseVerPart.Parameters.Add(new ParameterDefinition("part", ParameterAttributes.None, mod.TypeSystem.Int32));
            {
                var iVar = new VariableDefinition(mod.TypeSystem.Int32);
                var c0Var = new VariableDefinition(mod.TypeSystem.Char);
                var c1Var = new VariableDefinition(mod.TypeSystem.Char);
                var c2Var = new VariableDefinition(mod.TypeSystem.Char);
                parseVerPart.Body.Variables.Add(iVar);
                parseVerPart.Body.Variables.Add(c0Var);
                parseVerPart.Body.Variables.Add(c1Var);
                parseVerPart.Body.Variables.Add(c2Var);
                parseVerPart.Body.InitLocals = true;

                var il = parseVerPart.Body.GetILProcessor();
                var loopCond = il.Create(OpCodes.Ldloc, iVar);
                var loopNext = il.Create(OpCodes.Ldloc, iVar);
                var retFallback = il.Create(OpCodes.Ldarg_1);
                var retMinor = il.Create(OpCodes.Ldloc, c2Var);

                // if (string.IsNullOrEmpty(ver)) goto fallback;
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Call, strIsNullOrEmpty));
                il.Append(il.Create(OpCodes.Brtrue, retFallback));

                // i = 0; goto loopCond;
                il.Append(il.Create(OpCodes.Ldc_I4_0));
                il.Append(il.Create(OpCodes.Stloc, iVar));
                il.Append(il.Create(OpCodes.Br, loopCond));

                // loopBody:
                var loopBody = il.Create(OpCodes.Ldarg_0);
                il.Append(loopBody);
                il.Append(il.Create(OpCodes.Ldloc, iVar));
                il.Append(il.Create(OpCodes.Callvirt, strGetChars));
                il.Append(il.Create(OpCodes.Stloc, c0Var));

                // if (c0 < '0' || c0 > '9') goto loopNext
                il.Append(il.Create(OpCodes.Ldloc, c0Var));
                il.Append(il.Create(OpCodes.Ldc_I4, (int)'0'));
                il.Append(il.Create(OpCodes.Blt, loopNext));
                il.Append(il.Create(OpCodes.Ldloc, c0Var));
                il.Append(il.Create(OpCodes.Ldc_I4, (int)'9'));
                il.Append(il.Create(OpCodes.Bgt, loopNext));

                // c1 = ver[i+1]; if (c1 != '.') goto loopNext
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Ldloc, iVar));
                il.Append(il.Create(OpCodes.Ldc_I4_1));
                il.Append(il.Create(OpCodes.Add));
                il.Append(il.Create(OpCodes.Callvirt, strGetChars));
                il.Append(il.Create(OpCodes.Stloc, c1Var));
                il.Append(il.Create(OpCodes.Ldloc, c1Var));
                il.Append(il.Create(OpCodes.Ldc_I4, (int)'.'));
                il.Append(il.Create(OpCodes.Bne_Un, loopNext));

                // c2 = ver[i+2]; if (c2 < '0' || c2 > '9') goto loopNext
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Ldloc, iVar));
                il.Append(il.Create(OpCodes.Ldc_I4_2));
                il.Append(il.Create(OpCodes.Add));
                il.Append(il.Create(OpCodes.Callvirt, strGetChars));
                il.Append(il.Create(OpCodes.Stloc, c2Var));
                il.Append(il.Create(OpCodes.Ldloc, c2Var));
                il.Append(il.Create(OpCodes.Ldc_I4, (int)'0'));
                il.Append(il.Create(OpCodes.Blt, loopNext));
                il.Append(il.Create(OpCodes.Ldloc, c2Var));
                il.Append(il.Create(OpCodes.Ldc_I4, (int)'9'));
                il.Append(il.Create(OpCodes.Bgt, loopNext));

                // Found! if (part != 0) return c2 - '0'; else return c0 - '0';
                il.Append(il.Create(OpCodes.Ldarg_1));
                il.Append(il.Create(OpCodes.Brtrue, retMinor));
                il.Append(il.Create(OpCodes.Ldloc, c0Var));
                il.Append(il.Create(OpCodes.Ldc_I4, (int)'0'));
                il.Append(il.Create(OpCodes.Sub));
                il.Append(il.Create(OpCodes.Ret));

                il.Append(retMinor);
                il.Append(il.Create(OpCodes.Ldc_I4, (int)'0'));
                il.Append(il.Create(OpCodes.Sub));
                il.Append(il.Create(OpCodes.Ret));

                // loopNext: i++
                il.Append(loopNext);
                il.Append(il.Create(OpCodes.Ldc_I4_1));
                il.Append(il.Create(OpCodes.Add));
                il.Append(il.Create(OpCodes.Stloc, iVar));

                // loopCond: i + 2 < ver.Length
                il.Append(loopCond);
                il.Append(il.Create(OpCodes.Ldc_I4_2));
                il.Append(il.Create(OpCodes.Add));
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Callvirt, strGetLength));
                il.Append(il.Create(OpCodes.Blt, loopBody));

                // fallback: part == 0 ? 2 : 0
                var fbZero = il.Create(OpCodes.Ldc_I4_0);
                il.Append(retFallback);
                il.Append(il.Create(OpCodes.Brtrue, fbZero));
                il.Append(il.Create(OpCodes.Ldc_I4_2));
                il.Append(il.Create(OpCodes.Ret));
                il.Append(fbZero);
                il.Append(il.Create(OpCodes.Ret));
            }
            glType.Methods.Add(parseVerPart);

            var boundApiField = glType.Fields.First(f => f.Name == "BoundApi");

            // Patch 1: GL.LoadPlatformEntryPoints() -> set BoundApi to RenderApi.ES (12448) when UseGles()
            {
                var m = glType.Methods.First(x => x.Name == "LoadPlatformEntryPoints");
                m.Body.Instructions.Clear();
                var il = m.Body.GetILProcessor();
                var setEs = il.Create(OpCodes.Ldc_I4, 12448);
                var store = il.Create(OpCodes.Stsfld, boundApiField);
                il.Append(il.Create(OpCodes.Call, useGles));
                il.Append(il.Create(OpCodes.Brtrue, setEs));
                il.Append(il.Create(OpCodes.Ldc_I4, 12450));
                il.Append(il.Create(OpCodes.Br, store));
                il.Append(setEs);
                il.Append(store);
                il.Append(il.Create(OpCodes.Ret));
                Console.WriteLine("  [1/8] Patched GL.LoadPlatformEntryPoints");
            }

            // Patch 2: GraphicsDeviceManager.PlatformInitialize -> request SDL_GL_CONTEXT_PROFILE_ES + GLES 3.0/2.0
            {
                var gdm = mod.GetTypes().First(t => t.FullName == "Microsoft.Xna.Framework.GraphicsDeviceManager");
                var m = gdm.Methods.First(x => x.Name == "PlatformInitialize");
                var ins = m.Body.Instructions;
                var il = m.Body.GetILProcessor();

                // Locate: ldc.i4.s 17; ldc.i4.2; call Sdl/GL::SetAttribute; pop; ldc.i4.s 18; ldc.i4.1; call Sdl/GL::SetAttribute; pop
                int idx = -1;
                MethodReference sdlSetAttr = null;
                for (int i = 0; i < ins.Count - 7; i++)
                {
                    if (ins[i].OpCode == OpCodes.Ldc_I4_S && (sbyte)ins[i].Operand == 17 &&
                        ins[i + 1].OpCode == OpCodes.Ldc_I4_2 &&
                        ins[i + 2].OpCode == OpCodes.Call && ins[i + 2].Operand.ToString().Contains("SetAttribute") &&
                        ins[i + 4].OpCode == OpCodes.Ldc_I4_S && (sbyte)ins[i + 4].Operand == 18 &&
                        ins[i + 5].OpCode == OpCodes.Ldc_I4_1)
                    {
                        idx = i;
                        sdlSetAttr = (MethodReference)ins[i + 2].Operand;
                        break;
                    }
                }
                if (idx < 0) throw new InvalidOperationException("Could not find GL 2.1 SetAttribute sequence in GraphicsDeviceManager.PlatformInitialize");

                var origFirst = ins[idx];
                var afterOrig = ins[idx + 8];
                var esLabel = il.Create(OpCodes.Ldc_I4_S, (sbyte)21); // SDL_GL_CONTEXT_PROFILE_MASK

                il.InsertBefore(origFirst, il.Create(OpCodes.Call, useGles));
                il.InsertBefore(origFirst, il.Create(OpCodes.Brtrue, esLabel));

                // After original GL 2.1 block, jump over ES block
                il.InsertBefore(afterOrig, il.Create(OpCodes.Br, afterOrig));
                // ES block:
                il.InsertBefore(afterOrig, esLabel);
                il.InsertBefore(afterOrig, il.Create(OpCodes.Ldc_I4_4)); // SDL_GL_CONTEXT_PROFILE_ES
                il.InsertBefore(afterOrig, il.Create(OpCodes.Call, sdlSetAttr));
                il.InsertBefore(afterOrig, il.Create(OpCodes.Pop));

                il.InsertBefore(afterOrig, il.Create(OpCodes.Ldc_I4_S, (sbyte)17)); // MAJOR
                il.InsertBefore(afterOrig, il.Create(OpCodes.Call, getGlesMajor));
                il.InsertBefore(afterOrig, il.Create(OpCodes.Call, sdlSetAttr));
                il.InsertBefore(afterOrig, il.Create(OpCodes.Pop));

                il.InsertBefore(afterOrig, il.Create(OpCodes.Ldc_I4_S, (sbyte)18)); // MINOR
                il.InsertBefore(afterOrig, il.Create(OpCodes.Ldc_I4_0));
                il.InsertBefore(afterOrig, il.Create(OpCodes.Call, sdlSetAttr));
                il.InsertBefore(afterOrig, il.Create(OpCodes.Pop));

                Console.WriteLine("  [2/8] Patched GraphicsDeviceManager.PlatformInitialize (SDL GLES context)");
            }

            // Patch 3: GL.LoadEntryPoints -> load glClearDepthf instead of glClearDepth under GLES
            {
                var m = glType.Methods.First(x => x.Name == "LoadEntryPoints");
                var ins = m.Body.Instructions;
                var il = m.Body.GetILProcessor();
                var target = ins.FirstOrDefault(i => i.OpCode == OpCodes.Ldstr && (string)i.Operand == "glClearDepth");
                if (target == null) throw new InvalidOperationException("glClearDepth not found in GL.LoadEntryPoints");
                var nextAfterLdstr = target.Next;
                var useF = il.Create(OpCodes.Ldstr, "glClearDepthf");
                il.InsertBefore(target, il.Create(OpCodes.Call, useGles));
                il.InsertBefore(target, il.Create(OpCodes.Brtrue, useF));
                il.InsertBefore(nextAfterLdstr, il.Create(OpCodes.Br, nextAfterLdstr));
                il.InsertBefore(nextAfterLdstr, useF);
                Console.WriteLine("  [3/8] Patched GL.LoadEntryPoints (glClearDepthf under GLES)");
            }

            // Patch 4: GraphicsDevice.PlatformSetup -> parse "OpenGL ES X.Y" & clamp maxDrawBuffers >= 1
            {
                var gd = mod.GetTypes().First(t => t.FullName == "Microsoft.Xna.Framework.Graphics.GraphicsDevice");
                var m = gd.Methods.First(x => x.Name == "PlatformSetup");
                var ins = m.Body.Instructions;
                var il = m.Body.GetILProcessor();

                var majorField = gd.Fields.First(f => f.Name == "glMajorVersion");
                var minorField = gd.Fields.First(f => f.Name == "glMinorVersion");

                // Find first stfld glMajorVersion and stfld glMinorVersion inside try block
                var stMajor = ins.First(i => i.OpCode == OpCodes.Stfld && ((FieldReference)i.Operand).Name == "glMajorVersion");
                var stMinor = ins.First(i => i.OpCode == OpCodes.Stfld && ((FieldReference)i.Operand).Name == "glMinorVersion");

                // Find the stloc storing GL_VERSION string right before IsNullOrEmpty, and start replacing right after the Throw
                var getStrCall = ins.First(i => i.OpCode == OpCodes.Call && i.Operand.ToString().Contains("GL::GetString"));
                var verLocal = getStrCall.Next.Operand as VariableDefinition ?? m.Body.Variables[2];
                var throwIns = ins.First(i => i.OpCode == OpCodes.Throw);
                var parseStart = throwIns.Next;
                var afterMinor = stMinor.Next; // leave.s IL_0113

                // Insert new parsing instructions right before afterMinor, then remove old parseStart..stMinor
                var n0 = il.Create(OpCodes.Ldarg_0);
                il.InsertBefore(afterMinor, n0);
                il.InsertBefore(afterMinor, il.Create(OpCodes.Ldloc, verLocal));
                il.InsertBefore(afterMinor, il.Create(OpCodes.Ldc_I4_0));
                il.InsertBefore(afterMinor, il.Create(OpCodes.Call, parseVerPart));
                il.InsertBefore(afterMinor, il.Create(OpCodes.Stfld, majorField));
                il.InsertBefore(afterMinor, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(afterMinor, il.Create(OpCodes.Ldloc, verLocal));
                il.InsertBefore(afterMinor, il.Create(OpCodes.Ldc_I4_1));
                il.InsertBefore(afterMinor, il.Create(OpCodes.Call, parseVerPart));
                il.InsertBefore(afterMinor, il.Create(OpCodes.Stfld, minorField));

                // Retarget any branches to parseStart -> n0 (e.g. brfalse after IsNullOrEmpty)
                foreach (var inst in ins)
                {
                    if (inst.Operand == parseStart) inst.Operand = n0;
                }
                foreach (var eh in m.Body.ExceptionHandlers)
                {
                    if (eh.TryStart == parseStart) eh.TryStart = n0;
                }

                // Remove old instructions from parseStart through stMinor
                var cur = parseStart;
                while (cur != n0)
                {
                    var nxt = cur.Next;
                    il.Remove(cur);
                    cur = nxt;
                }

                // Clamp maxDrawBuffers >= 1 after GetInteger(34852, ref V_1)
                var maxDbConst = ins.First(i => i.OpCode == OpCodes.Ldc_I4 && (int)i.Operand == 34852);
                var ldlocaDb = maxDbConst.Next;
                var dbVar = (VariableDefinition)ldlocaDb.Operand;
                var afterGetInt = ldlocaDb.Next.Next; // instruction right after GL::GetInteger
                il.InsertBefore(afterGetInt, il.Create(OpCodes.Ldloc, dbVar));
                il.InsertBefore(afterGetInt, il.Create(OpCodes.Ldc_I4_1));
                il.InsertBefore(afterGetInt, il.Create(OpCodes.Bge, afterGetInt));
                il.InsertBefore(afterGetInt, il.Create(OpCodes.Ldc_I4_1));
                il.InsertBefore(afterGetInt, il.Create(OpCodes.Stloc, dbVar));

                Console.WriteLine("  [4/8] Patched GraphicsDevice.PlatformSetup (GLES version parser + drawBuffers clamp)");
            }

            // Patch 5: GraphicsCapabilities.PlatformInitialize -> SupportsFramebufferObjectARB |= (BoundApi == ES)
            {
                var gc = mod.GetTypes().First(t => t.FullName == "Microsoft.Xna.Framework.Graphics.GraphicsCapabilities");
                var m = gc.Methods.First(x => x.Name == "PlatformInitialize");
                var il = m.Body.GetILProcessor();
                var setFbo = m.Body.Instructions.First(i => i.OpCode == OpCodes.Call && i.Operand.ToString().Contains("set_SupportsFramebufferObjectARB"));
                // Stack right before setFbo: [this, bool]. Retarget branches pointing to setFbo -> firstOr so both paths execute the OR!
                var firstOr = il.Create(OpCodes.Ldsfld, boundApiField);
                foreach (var inst in m.Body.Instructions)
                    if (inst.Operand == setFbo) inst.Operand = firstOr;
                il.InsertBefore(setFbo, firstOr);
                il.InsertBefore(setFbo, il.Create(OpCodes.Ldc_I4, 12448));
                il.InsertBefore(setFbo, il.Create(OpCodes.Ceq));
                il.InsertBefore(setFbo, il.Create(OpCodes.Or));
                Console.WriteLine("  [5/8] Patched GraphicsCapabilities.PlatformInitialize (FBO support on GLES)");
            }

            // Patch 6: RasterizerState.PlatformApplyState -> guard GL.PolygonMode != null
            {
                var rs = mod.GetTypes().First(t => t.FullName == "Microsoft.Xna.Framework.Graphics.RasterizerState");
                var m = rs.Methods.First(x => x.Name == "PlatformApplyState");
                var ins = m.Body.Instructions;
                var il = m.Body.GetILProcessor();
                var polyField = glType.Fields.First(f => f.Name == "PolygonMode");

                var getFillMode = ins.First(i => i.OpCode == OpCodes.Call && i.Operand.ToString().Contains("get_FillMode"));
                var ldarg0BeforeFill = getFillMode.Previous;
                // Find the second PolygonModeDelegate::Invoke and jump to instruction right after it
                var polyInvokes = ins.Where(i => i.OpCode == OpCodes.Callvirt && i.Operand.ToString().Contains("PolygonModeDelegate::Invoke")).ToList();
                if (polyInvokes.Count != 2) throw new InvalidOperationException($"Expected 2 PolygonMode invokes, got {polyInvokes.Count}");
                var afterPoly = polyInvokes[1].Next;

                var checkStart = il.Create(OpCodes.Ldsfld, polyField);
                foreach (var inst in ins)
                    if (inst.Operand == ldarg0BeforeFill) inst.Operand = checkStart;
                il.InsertBefore(ldarg0BeforeFill, checkStart);
                il.InsertBefore(ldarg0BeforeFill, il.Create(OpCodes.Brfalse, afterPoly));
                Console.WriteLine("  [6/8] Patched RasterizerState.PlatformApplyState (null-guard GL.PolygonMode)");
            }

            // Patch 7: FramebufferHelper.BlitFramebuffer -> null-guard GL.ReadBuffer and GL.DrawBuffer
            {
                var fb = mod.GetTypes().First(t => t.FullName == "Microsoft.Xna.Framework.Graphics.GraphicsDevice/FramebufferHelper");
                var m = fb.Methods.First(x => x.Name == "BlitFramebuffer");
                var ins = m.Body.Instructions;
                var il = m.Body.GetILProcessor();

                var readBufFld = glType.Fields.First(f => f.Name == "ReadBuffer");
                var drawBufFld = glType.Fields.First(f => f.Name == "DrawBuffer");

                var ldRead = ins.First(i => i.OpCode == OpCodes.Ldsfld && ((FieldReference)i.Operand).Name == "ReadBuffer");
                var afterRead = ins.First(i => i.OpCode == OpCodes.Callvirt && i.Operand.ToString().Contains("ReadBufferDelegate::Invoke")).Next;
                var ldDraw = ins.First(i => i.OpCode == OpCodes.Ldsfld && ((FieldReference)i.Operand).Name == "DrawBuffer");
                var afterDraw = ins.First(i => i.OpCode == OpCodes.Callvirt && i.Operand.ToString().Contains("DrawBufferDelegate::Invoke")).Next;

                il.InsertBefore(ldRead, il.Create(OpCodes.Ldsfld, readBufFld));
                il.InsertBefore(ldRead, il.Create(OpCodes.Brfalse, ldDraw));

                var drawGuard = il.Create(OpCodes.Ldsfld, drawBufFld);
                // Retarget the brfalse we just inserted to jump to drawGuard (not ldDraw directly)
                ldRead.Previous.Operand = drawGuard;
                il.InsertBefore(ldDraw, drawGuard);
                il.InsertBefore(ldDraw, il.Create(OpCodes.Brfalse, afterDraw));

                Console.WriteLine("  [7/8] Patched FramebufferHelper.BlitFramebuffer (null-guard ReadBuffer/DrawBuffer)");
            }

            // Patch 8: GL.TexParameter -> ignore GL_TEXTURE_LOD_BIAS (0x8501) & GL_TEXTURE_BORDER_COLOR (0x1004) on GLES,
            // and map GL_CLAMP_TO_BORDER (0x812D) -> GL_CLAMP_TO_EDGE (0x812F) on GLES.
            {
                foreach (var m in glType.Methods.Where(x => x.Name == "TexParameter" && x.Parameters.Count == 3))
                {
                    var p2 = m.Parameters[2].ParameterType.FullName;
                    var il = m.Body.GetILProcessor();
                    var first = m.Body.Instructions[0];

                    if (p2 == "System.Single" || p2 == "System.Single[]")
                    {
                        var retIns = il.Create(OpCodes.Ret);
                        // if (BoundApi != 12448) goto first
                        il.InsertBefore(first, il.Create(OpCodes.Ldsfld, boundApiField));
                        il.InsertBefore(first, il.Create(OpCodes.Ldc_I4, 12448));
                        il.InsertBefore(first, il.Create(OpCodes.Bne_Un, first));
                        // if (name == 0x8501 || name == 0x1004) return;
                        il.InsertBefore(first, il.Create(OpCodes.Ldarg_1));
                        il.InsertBefore(first, il.Create(OpCodes.Ldc_I4, 0x8501));
                        il.InsertBefore(first, il.Create(OpCodes.Beq, retIns));
                        il.InsertBefore(first, il.Create(OpCodes.Ldarg_1));
                        il.InsertBefore(first, il.Create(OpCodes.Ldc_I4, 0x1004));
                        il.InsertBefore(first, il.Create(OpCodes.Bne_Un, first));
                        il.InsertBefore(first, retIns);
                    }
                    else if (p2 == "System.Int32")
                    {
                        // if (BoundApi == 12448 && value == 0x812D) value = 0x812F;
                        il.InsertBefore(first, il.Create(OpCodes.Ldsfld, boundApiField));
                        il.InsertBefore(first, il.Create(OpCodes.Ldc_I4, 12448));
                        il.InsertBefore(first, il.Create(OpCodes.Bne_Un, first));
                        il.InsertBefore(first, il.Create(OpCodes.Ldarg_2));
                        il.InsertBefore(first, il.Create(OpCodes.Ldc_I4, 0x812D));
                        il.InsertBefore(first, il.Create(OpCodes.Bne_Un, first));
                        il.InsertBefore(first, il.Create(OpCodes.Ldc_I4, 0x812F));
                        il.InsertBefore(first, il.Create(OpCodes.Starg_S, m.Parameters[2]));
                    }
                }
                Console.WriteLine("  [8/8] Patched GL.TexParameter (GLES LOD_BIAS / BORDER_COLOR / CLAMP_TO_BORDER guards)");
            }

            // Simplify/fix short branches across all modified methods
            foreach (var t in mod.GetTypes())
            {
                foreach (var m in t.Methods)
                {
                    if (!m.HasBody) continue;
                    // Expand all short branch opcodes to long form so no overflow can ever occur
                    foreach (var ins in m.Body.Instructions)
                    {
                        if (ins.OpCode == OpCodes.Br_S) ins.OpCode = OpCodes.Br;
                        else if (ins.OpCode == OpCodes.Brfalse_S) ins.OpCode = OpCodes.Brfalse;
                        else if (ins.OpCode == OpCodes.Brtrue_S) ins.OpCode = OpCodes.Brtrue;
                        else if (ins.OpCode == OpCodes.Beq_S) ins.OpCode = OpCodes.Beq;
                        else if (ins.OpCode == OpCodes.Bne_Un_S) ins.OpCode = OpCodes.Bne_Un;
                        else if (ins.OpCode == OpCodes.Bge_S) ins.OpCode = OpCodes.Bge;
                        else if (ins.OpCode == OpCodes.Bge_Un_S) ins.OpCode = OpCodes.Bge_Un;
                        else if (ins.OpCode == OpCodes.Bgt_S) ins.OpCode = OpCodes.Bgt;
                        else if (ins.OpCode == OpCodes.Bgt_Un_S) ins.OpCode = OpCodes.Bgt_Un;
                        else if (ins.OpCode == OpCodes.Ble_S) ins.OpCode = OpCodes.Ble;
                        else if (ins.OpCode == OpCodes.Ble_Un_S) ins.OpCode = OpCodes.Ble_Un;
                        else if (ins.OpCode == OpCodes.Blt_S) ins.OpCode = OpCodes.Blt;
                        else if (ins.OpCode == OpCodes.Blt_Un_S) ins.OpCode = OpCodes.Blt_Un;
                        else if (ins.OpCode == OpCodes.Leave_S) ins.OpCode = OpCodes.Leave;
                    }
                }
            }

            SaveAssemblyInPlace(asm, mgPath);
            Console.WriteLine($"[YuppiePatcher] Saved patched {mgPath}");
        }

        private static void PatchGame(string gamePath, string audioDllPath)
        {
            Console.WriteLine($"[YuppiePatcher] Patching game.dll: {gamePath} (audio: {audioDllPath})");
            var resolver = new DefaultAssemblyResolver();
            resolver.AddSearchDirectory(Path.GetDirectoryName(Path.GetFullPath(gamePath)));
            resolver.AddSearchDirectory(Path.GetDirectoryName(Path.GetFullPath(audioDllPath)));

            var rp = new ReaderParameters { AssemblyResolver = resolver, ReadWrite = false };
            var gameAsm = AssemblyDefinition.ReadAssembly(gamePath, rp);
            var audioAsm = AssemblyDefinition.ReadAssembly(audioDllPath, rp);

            var openAlType = audioAsm.MainModule.GetTypes().FirstOrDefault(t => t.FullName == "YuppieAudio.OpenALSoundPlayer");
            if (openAlType == null)
                throw new InvalidOperationException("YuppieAudio.OpenALSoundPlayer not found in " + audioDllPath);
            var openAlCtor = openAlType.Methods.First(m => m.IsConstructor && !m.IsStatic && m.Parameters.Count == 0);
            var importedCtor = gameAsm.MainModule.ImportReference(openAlCtor);

            var smc = gameAsm.MainModule.GetTypes().First(t => t.FullName == "game.sound.SoundMusicComponent");
            var initMethod = smc.Methods.First(m => m.Name == "Initialize" && m.Parameters.Count == 0);

            // Convert from win-x64 PE32+ (AMD64) to AnyCPU IL-only so CoreCLR loads it on ARM64 Linux
            bool archChanged = false;
            if (gameAsm.MainModule.Architecture != TargetArchitecture.I386 ||
                (gameAsm.MainModule.Attributes & (ModuleAttributes.Required32Bit | ModuleAttributes.Preferred32Bit)) != 0 ||
                (gameAsm.MainModule.Attributes & ModuleAttributes.ILOnly) == 0)
            {
                gameAsm.MainModule.Architecture = TargetArchitecture.I386;
                gameAsm.MainModule.Attributes = (gameAsm.MainModule.Attributes & ~ModuleAttributes.Required32Bit & ~ModuleAttributes.Preferred32Bit) | ModuleAttributes.ILOnly;
                archChanged = true;
                Console.WriteLine("  Converted game.dll PE header to AnyCPU (ILOnly)");
            }

            int replaced = 0;
            bool alreadyAudio = false;
            foreach (var ins in initMethod.Body.Instructions)
            {
                if (ins.OpCode == OpCodes.Newobj && ins.Operand is MethodReference mr)
                {
                    if (mr.DeclaringType.FullName == "game.sound.FMODPlayer")
                    {
                        ins.Operand = importedCtor;
                        replaced++;
                    }
                    else if (mr.DeclaringType.FullName == "YuppieAudio.OpenALSoundPlayer")
                    {
                        alreadyAudio = true;
                    }
                }
            }

            if (alreadyAudio && !archChanged)
            {
                Console.WriteLine("[YuppiePatcher] game.dll already uses OpenALSoundPlayer and AnyCPU; skipping.");
                audioAsm.Dispose();
                gameAsm.Dispose();
                return;
            }

            if (replaced == 0 && !alreadyAudio)
                throw new InvalidOperationException("Could not find 'newobj FMODPlayer::.ctor()' in SoundMusicComponent.Initialize");

            if (replaced > 0)
                Console.WriteLine($"  Replaced {replaced} FMODPlayer instantiation(s) with YuppieAudio.OpenALSoundPlayer");
            audioAsm.Dispose();
            SaveAssemblyInPlace(gameAsm, gamePath);
            Console.WriteLine($"[YuppiePatcher] Saved patched {gamePath}");
        }

        private static void ConvertToAnyCpu(string dllPath)
        {
            Console.WriteLine($"[YuppiePatcher] Checking AnyCPU PE header: {dllPath}");
            var resolver = new DefaultAssemblyResolver();
            resolver.AddSearchDirectory(Path.GetDirectoryName(Path.GetFullPath(dllPath)));
            var asm = AssemblyDefinition.ReadAssembly(dllPath, new ReaderParameters { AssemblyResolver = resolver, ReadWrite = false });
            if (asm.MainModule.Architecture == TargetArchitecture.I386 &&
                (asm.MainModule.Attributes & (ModuleAttributes.Required32Bit | ModuleAttributes.Preferred32Bit)) == 0 &&
                (asm.MainModule.Attributes & ModuleAttributes.ILOnly) != 0)
            {
                Console.WriteLine($"[YuppiePatcher] {Path.GetFileName(dllPath)} is already AnyCPU; skipping.");
                asm.Dispose();
                return;
            }
            asm.MainModule.Architecture = TargetArchitecture.I386;
            asm.MainModule.Attributes = (asm.MainModule.Attributes & ~ModuleAttributes.Required32Bit & ~ModuleAttributes.Preferred32Bit) | ModuleAttributes.ILOnly;
            SaveAssemblyInPlace(asm, dllPath);
            Console.WriteLine($"  Converted {Path.GetFileName(dllPath)} PE header to AnyCPU (ILOnly)");
        }
    }
}

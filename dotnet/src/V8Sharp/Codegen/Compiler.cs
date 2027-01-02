// Port of the unoptimized parts of src/codegen/compiler.{h,cc}: toplevel
// script compilation (CompileToplevel, IterativelyExecuteAndFinalize-
// UnoptimizedCompilationJobs, InstallUnoptimizedCode), lazy function
// compilation (Compiler::Compile), eval and dynamic functions
// (GetFunctionFromEval, GetFunctionFromValidatedString,
// Runtime_ResolvePossiblyDirectEval / CompileGlobalEval), SyntaxError
// reporting (PendingCompilationErrorHandler::ReportErrors) and the script
// context setup of Execution::CallScript (NewScriptContext,
// src/execution/execution.cc).
//
// The compilation cache (CompilationCacheScript, CompilationCacheEval) is in
// CompilationCache.cs.
//
// Deviations: source positions are collected eagerly.
using System.Runtime.CompilerServices;
using V8Sharp.Ast;
using V8Sharp.Interpreter;
using V8Sharp.Parsing;

namespace V8Sharp
{
    public sealed partial class Isolate
    {
        /// <summary>The ParsingFlags derived from <see cref="Flags"/> (cached by the compiler).</summary>
        internal ParsingFlags? CompilerParsingFlags;

        /// <summary>The ScopeInfo provider of the compiler.</summary>
        internal Objects.ScopeInfoProvider? CompilerScopeInfoProvider;
    }
}

namespace V8Sharp.Codegen
{
    public static partial class Compiler
    {
        /// <summary>Registers the compiler on an isolate (lazy compilation, dynamic functions, the call printer).</summary>
        public static void Install(Isolate isolate)
        {
            isolate.CompileLazyHook = CompileLazy;
            isolate.DynamicFunctionCompiler = DynamicFunctionCompiler.Instance;
            isolate.CallPrinter = CompilerCallPrinter.Instance;
        }

        // ---- Flags --------------------------------------------------------------------------

        static ParsingFlags ParsingFlagsFor(Isolate isolate)
        {
            if (isolate.CompilerParsingFlags is { } cached) return cached;
            FlagList f = isolate.Flags;
            // The regexp literal syntax check of the parser reads it (process-wide).
            V8Sharp.RegExp.RegExpParser.JsRegExpBufferBoundaries = f.js_regexp_buffer_boundaries;
            var flags = new ParsingFlags
            {
                allow_natives_syntax = f.allow_natives_syntax,
                stack_size = f.stack_size,
                lazy = f.lazy,
                max_lazy = f.max_lazy,
                // Deviation: source positions are always collected (V8 collects them lazily).
                enable_lazy_source_positions = false,
                stress_lazy_source_positions = f.stress_lazy_source_positions,
                log_function_events = f.log_function_events,
                print_scopes = f.print_scopes,
                script_context_cells = f.script_context_cells,
                function_context_cells = f.function_context_cells,
                function_context_cells_max_size = f.function_context_cells_max_size,
                ignition_elide_redundant_tdz_checks = f.ignition_elide_redundant_tdz_checks,
                enable_experimental_regexp_engine = f.enable_experimental_regexp_engine,
                use_strict = f.use_strict,
                fuzzing = f.fuzzing,
                allow_natives_for_differential_fuzzing = f.allow_natives_for_differential_fuzzing,
                hole_fuzzing = f.hole_fuzzing,
                sandbox_testing = f.sandbox_testing,
                sandbox_fuzzing = f.sandbox_fuzzing,
                verify_bytecode_full = f.verify_bytecode_full,
                js_decorators = f.js_decorators,
                js_source_phase_imports = f.js_source_phase_imports,
                js_defer_import_eval = f.js_defer_import_eval,
                harmony_import_attributes = f.harmony_import_attributes,
                js_esm_ns_reexport = f.js_esm_ns_reexport,
            };
            isolate.CompilerParsingFlags = flags;
            return flags;
        }

        static ScopeInfoProvider ScopeInfoProviderFor(Isolate isolate) =>
            isolate.CompilerScopeInfoProvider ??= new ScopeInfoProvider(isolate);

        static UnoptimizedCompileFlags.ScriptDetails DetailsOf(Isolate isolate, Script script) => new(
            script.Id,
            script.IsUserJavaScript(),
            isolate.Flags.use_strict ? LanguageMode.Strict : LanguageMode.Sloppy,
            script.IsReplMode,
            script.OriginOptionsIsModule,
            false,
            script.IsWrapped,
            script.HasEvalOrigin);

        static UnoptimizedCompileFlags.FunctionDetails DetailsOf(SharedFunctionInfo shared) => new(
            shared.LanguageMode,
            shared.Kind,
            shared.SyntaxKind,
            shared.RequiresInstanceMembersInitializer,
            shared.ClassScopeHasPrivateBrand,
            shared.HasStaticPrivateMethodsOrAccessors,
            shared.PrivateNameLookupSkipsOuterClass,
            shared.IsToplevel,
            shared.IsHoistedInContext);

        // isolate->ast_string_constants(): created once per isolate (they cache
        // their internalized strings, CompilerHeap.RawString), not per parse.
        static readonly ConditionalWeakTable<Isolate, AstStringConstants> s_astStringConstants = new();

        static AstStringConstants AstStringConstantsFor(Isolate isolate) =>
            s_astStringConstants.GetValue(isolate, static _ => new AstStringConstants());

        static ParseInfo NewParseInfo(Isolate isolate, UnoptimizedCompileFlags flags)
        {
            var parseInfo = new ParseInfo(flags, AstStringConstantsFor(isolate), ParsingFlagsFor(isolate));
            parseInfo.set_scope_info_provider(ScopeInfoProviderFor(isolate));
            parseInfo.set_regexp_syntax_validator(RegExpSyntaxValidator.Instance);
            return parseInfo;
        }

        // ---- Toplevel scripts ------------------------------------------------------------------

        /// <summary>
        /// Compiler::GetSharedFunctionInfoForScript: compiles a classic script and
        /// returns its toplevel SharedFunctionInfo. Throws the SyntaxError.
        /// </summary>
        public static SharedFunctionInfo CompileScript(Isolate isolate, Script script, bool isReplMode = false)
        {
            script.IsReplMode = isReplMode;
            UnoptimizedCompileFlags flags = UnoptimizedCompileFlags.ForScriptCompile(ParsingFlagsFor(isolate),
                DetailsOf(isolate, script));
            ParseInfo parseInfo = NewParseInfo(isolate, flags);
            return CompileToplevel(isolate, parseInfo, script, null);
        }

        /// <summary>
        /// Compiler::GetSharedFunctionInfoForScript (GetSharedFunctionInfoForScriptImpl):
        /// the toplevel SharedFunctionInfo of a script with this source and origin,
        /// from the isolate's compilation cache or compiled into a new Script and
        /// put in the cache. Throws the SyntaxError.
        /// </summary>
        public static SharedFunctionInfo GetSharedFunctionInfoForScript(Isolate isolate, JSString source,
            in ScriptDetails scriptDetails)
        {
            LanguageMode languageMode = isolate.Flags.use_strict ? LanguageMode.Strict : LanguageMode.Sloppy;

            // For extensions or REPL mode scripts neither do a compilation cache lookup,
            // nor put the compilation result back into the cache.
            CompilationCacheScript? cache = scriptDetails.IsReplMode ? null : CompilationCacheScript.For(isolate, languageMode);
            string? sourceString = null;
            if (cache is not null)
            {
                // First check per-isolate compilation cache.
                sourceString = source.ToString();
                if (cache.Lookup(sourceString, scriptDetails) is { } cached) return cached;
            }

            // No cache entry found compile the script.
            Script script = isolate.Factory.NewScript(source);
            if (sourceString is not null) script.SetSourceString(sourceString);
            script.Name = scriptDetails.NameObj;
            script.LineOffset = scriptDetails.LineOffset;
            script.ColumnOffset = scriptDetails.ColumnOffset;
            script.OriginOptionsIsModule = scriptDetails.IsModule;
            script.OriginOptionsIsSharedCrossOrigin = scriptDetails.IsSharedCrossOrigin;
            SharedFunctionInfo result = CompileScript(isolate, script, scriptDetails.IsReplMode);

            // Add the result to the isolate cache.
            cache?.Put(sourceString!, scriptDetails, result);
            return result;
        }

        /// <summary>
        /// Compiles a script (through the compilation cache) and returns its
        /// toplevel closure in the current native context (ScriptCompiler::Compile
        /// + UnboundScript::BindToCurrentContext).
        /// </summary>
        public static JSFunction CompileScript(Isolate isolate, JSString source, JSValue name, int lineOffset = 0,
            int columnOffset = 0, bool isReplMode = false)
        {
            SharedFunctionInfo shared = GetSharedFunctionInfoForScript(isolate, source,
                new ScriptDetails(name, lineOffset, columnOffset, IsReplMode: isReplMode));
            return isolate.Factory.NewFunction(shared, isolate.NativeContext);
        }

        /// <summary>
        /// ScriptCompiler::CompileModule: compiles a module script (through the
        /// compilation cache) and creates its SourceTextModule
        /// (Factory::NewSourceTextModule). Throws the SyntaxError.
        /// </summary>
        public static SourceTextModule CompileModule(Isolate isolate, JSString source, JSValue name)
        {
            SharedFunctionInfo shared = GetSharedFunctionInfoForScript(isolate, source, new ScriptDetails(name, IsModule: true));
            return SourceTextModule.New(isolate, shared);
        }

        /// <summary>
        /// Execution::CallScript: creates the script context (NewScriptContext)
        /// and runs the toplevel code with the global proxy as receiver.
        /// </summary>
        public static JSValue RunScript(Isolate isolate, JSFunction scriptFunction)
        {
            if (scriptFunction.Context.IsNativeContext && scriptFunction.Shared.IsScript)
            {
                scriptFunction.Context = NewScriptContext(isolate, scriptFunction);
            }
            return Execution.Call(isolate, scriptFunction, scriptFunction.Context.NativeContext.GlobalProxyObject, []);
        }

        /// <summary>Compiles and runs a script in the current native context.</summary>
        public static JSValue CompileAndRun(Isolate isolate, string source, string name = "")
        {
            JSFunction function = CompileScript(isolate, isolate.Factory.NewStringFromUtf16(source),
                isolate.Factory.NewStringFromUtf16(name));
            return RunScript(isolate, function);
        }

        /// <summary>NewScriptContext (execution.cc).</summary>
        static Context NewScriptContext(Isolate isolate, JSFunction function)
        {
            SharedFunctionInfo sfi = function.Shared;
            Script script = sfi.Script!;
            ScopeInfo scopeInfo = sfi.ScopeInfo;
            var nativeContext = (NativeContext)function.Context;
            JSGlobalObject globalObject = nativeContext.GlobalObject;
            ScriptContextTable scriptContext = nativeContext.ScriptContextTable;

            using (isolate.EnterContext(nativeContext))
            {
                // Find name clashes.
                for (int i = 0; i < scopeInfo.ContextLocalCount; i++)
                {
                    JSString name = scopeInfo.ContextLocalName(i);
                    VariableMode mode = scopeInfo.ContextLocalMode(i);
                    if (scriptContext.Lookup(name, out ScopeInfo.VariableLookupResult lookup))
                    {
                        if (Globals.IsLexicalVariableMode(mode) || Globals.IsLexicalVariableMode(lookup.Mode))
                        {
                            Context context = scriptContext.Get(lookup.ContextIndex);
                            // If we are trying to redeclare a REPL-mode let as a let, REPL-mode const
                            // as a const, allow it.
                            if (!(mode == lookup.Mode && Globals.IsLexicalVariableMode(mode) && scopeInfo.IsReplModeScope &&
                                  context.ScopeInfo.IsReplModeScope))
                            {
                                // https://tc39.es/ecma262/#sec-globaldeclarationinstantiation:
                                // If envRec.HasLexicalDeclaration(name) is true, throw a SyntaxError
                                // exception.
                                isolate.ThrowAt(isolate.Factory.NewSyntaxError(MessageTemplate.VarRedeclaration, name),
                                    new MessageLocation(script, 0, 1));
                            }
                        }
                    }

                    if (Globals.IsLexicalVariableMode(mode))
                    {
                        if (JSGlobalObject.HasRestrictedGlobalProperty(isolate, globalObject, name))
                        {
                            // https://tc39.es/ecma262/#sec-globaldeclarationinstantiation 3.a:
                            // If envRec.HasVarDeclaration(name) is true, throw a SyntaxError
                            // exception.
                            isolate.ThrowAt(isolate.Factory.NewSyntaxError(MessageTemplate.VarRedeclaration, name),
                                new MessageLocation(script, 0, 1));
                        }
                        JSGlobalObject.InvalidatePropertyCell(isolate, globalObject, name);
                    }
                }

                Context result = isolate.Factory.NewScriptContext(nativeContext, scopeInfo);
                result.Initialize();
                // In REPL mode, we are allowed to add/modify let/const variables.
                // We use the previous defined script context for those.
                bool ignoreDuplicates = scopeInfo.IsReplModeScope;
                nativeContext.ScriptContextTable = ScriptContextTable.Add(isolate, scriptContext, result, ignoreDuplicates);
                return result;
            }
        }

        /// <summary>Parser::HandleDebugMagicComments: stores the sourceURL and sourceMappingURL comments on the script.</summary>
        static void HandleDebugMagicComments(Isolate isolate, Parser parser, Script script)
        {
            string? sourceUrl = parser.SourceUrl();
            if (sourceUrl is not null) script.SourceUrl = isolate.Factory.InternalizeString(sourceUrl);
            string? sourceMappingUrl = parser.SourceMappingUrl();
            // The API can provide a source map URL and the API should take precedence.
            if (sourceMappingUrl is not null && script.SourceMappingUrl.IsUndefined)
            {
                script.SourceMappingUrl = isolate.Factory.InternalizeString(sourceMappingUrl);
            }
        }

        /// <summary>CompileToplevel (compiler.cc).</summary>
        static SharedFunctionInfo CompileToplevel(Isolate isolate, ParseInfo parseInfo, Script script, ScopeInfo? outerScopeInfo)
        {
#if V8SHARP_NATIVE_HEAP
            // The syntax tree and the bytecode builders keep references the collector cannot see.
            using var noCollection = new Ref.NoCollectionScope();
#endif
            if (!RuntimeHelpers.TryEnsureSufficientExecutionStack()) isolate.StackOverflow();

            // parsing::ParseProgram, keeping the parser for
            // Parser::HandleDebugMagicComments.
            parseInfo.set_character_stream(ScannerStream.For(((IParsingScript)script).source()));
            var parser = new Parser(parseInfo);
            parser.ParseProgram(script, parseInfo, outerScopeInfo);
            HandleDebugMagicComments(isolate, parser, script);
            if (parseInfo.literal() is null)
            {
                ReportPendingMessages(isolate, parseInfo, script);
            }
            // Parser::HandleDebugMagicComments.
            if (parseInfo.source_url_magic_comment is { } sourceUrl)
            {
                script.SourceUrl = isolate.Factory.InternalizeString(sourceUrl);
            }

            var heap = new CompilerHeap(isolate, script);
            FunctionLiteral literal = parseInfo.literal()!;
            SharedFunctionInfo shared = heap.GetOrCreateSharedFunctionInfo(literal, isToplevel: true);

            if (!IterativelyExecuteAndFinalizeUnoptimizedCompilationJobs(isolate, parseInfo, heap))
            {
                ReportPendingMessages(isolate, parseInfo, script);
            }
            ReportWarnings(isolate, parseInfo, script);
            script.State = Script.CompilationState.Compiled;
            return shared;
        }

        /// <summary>
        /// IterativelyExecuteAndFinalizeUnoptimizedCompilationJobs: compiles the
        /// literal and every inner function the generator compiles eagerly.
        /// </summary>
        static bool IterativelyExecuteAndFinalizeUnoptimizedCompilationJobs(Isolate isolate, ParseInfo parseInfo,
            CompilerHeap heap, bool asmWasmBroken = false)
        {
            DeclarationScope.AllocateScopeInfos(parseInfo, ScopeInfoProviderFor(isolate));

            var functionsToCompile = new List<FunctionLiteral> { parseInfo.literal()! };
            // The finalized functions, for CompileAllWithBaseline (--always-sparkplug).
            List<SharedFunctionInfo>? finalized = isolate.Flags.always_sparkplug ? [] : null;
            while (functionsToCompile.Count != 0)
            {
                FunctionLiteral literal = functionsToCompile[^1];
                functionsToCompile.RemoveAt(functionsToCompile.Count - 1);
                SharedFunctionInfo shared = heap.GetOrCreateSharedFunctionInfo(literal, literal.is_toplevel());
                if (shared.IsCompiled) continue;

                // ExecuteSingleUnoptimizedCompilationJob (V8 14.7): an asm.js module
                // is validated and translated to wasm; if validation fails, it falls
                // through to the standard unoptimized compile.
                if (UseAsmWasm(isolate, literal, asmWasmBroken))
                {
                    var asmJob = new AsmJs.AsmJs.AsmJsCompilationJob(isolate, parseInfo, literal, heap.Script.SourceString);
                    if (asmJob.ExecuteJob())
                    {
                        // FinalizeSingleUnoptimizedCompilationJob: InstallUnoptimizedCode
                        // with the asm_wasm_data.
                        UpdateSharedFunctionFlagsAfterCompilation(shared, literal);
                        if (asmJob.FinalizeJob(shared) is { } asmWasmData)
                        {
                            shared.FeedbackMetadata = FeedbackMetadata.Empty;
                            shared.FunctionData = asmWasmData;
                            shared.BuiltinId = Builtin.InstantiateAsmJs;
                            continue;
                        }
                    }
                    // asm.js validation failed, fall through to standard unoptimized compile.
                }

                var job = new InterpreterCompilationJob(parseInfo, literal, functionsToCompile);
                if (job.ExecuteJob() != InterpreterCompilationJob.Status.SUCCEEDED) return false;
                if (job.FinalizeJob(heap) != InterpreterCompilationJob.Status.SUCCEEDED) return false;
                InstallUnoptimizedCode(isolate, job.compilation_info(), shared, literal);
                finalized?.Add(shared);
            }
            if (finalized is not null) CompileAllWithBaseline(isolate, finalized);
            return true;
        }

        /// <summary>
        /// FinalizeUnoptimizedCompilation: PendingCompilationErrorHandler::ReportWarnings
        /// (the asm.js validation failures) as warning messages.
        /// </summary>
        static void ReportWarnings(Isolate isolate, ParseInfo parseInfo, Script script)
        {
            PendingCompilationErrorHandler handler = parseInfo.pending_error_handler();
            if (!handler.has_pending_warnings()) return;
            foreach (PendingCompilationErrorHandler.MessageDetails warning in handler.warning_messages())
            {
                var location = new MessageLocation(script, warning.start_pos(), warning.end_pos());
                string? arg = warning.ArgCount() > 0 ? warning.ArgString(0) : null;
                JSValue argument = arg is null ? JSValue.Undefined : isolate.Factory.NewStringFromUtf16(arg);
                JSMessageObject message = MessageHandler.MakeMessageObject(isolate, warning.message(), location, argument);
                message.ErrorLevel = AsmJs.AsmJs.kMessageWarning;
                MessageHandler.ReportMessage(isolate, location, message);
            }
        }

        /// <summary>
        /// UseAsmWasm (compiler.cc, V8 14.7): whether to validate the literal as
        /// an asm.js module.
        /// </summary>
        static bool UseAsmWasm(Isolate isolate, FunctionLiteral literal, bool asmWasmBroken)
        {
            // Check whether asm.js validation is enabled.
            if (!isolate.Flags.validate_asm) return false;

            // Without compiled wasm (WasmModuleCompiler.IsEnabled) the optimizing compiler runs asm.js much faster as JavaScript.
            if (!System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported && !Wasm.WasmModuleCompiler.ToMachineCode) return false;

            // Modules that have validated successfully, but were subsequently broken by
            // invalid module instantiation attempts are off limit forever.
            if (asmWasmBroken) return false;

            // In stress mode we want to run the validator on everything.
            if (isolate.Flags.stress_validate_asm) return true;

            // In general, we respect the "use asm" directive.
            return literal.scope().IsAsmModule();
        }

        /// <summary>UpdateSharedFunctionFlagsAfterCompilation.</summary>
        static void UpdateSharedFunctionFlagsAfterCompilation(SharedFunctionInfo shared, FunctionLiteral literal)
        {
            shared.HasDuplicateParameters = literal.has_duplicate_parameters();
            shared.UpdateAndFinalizeExpectedNofPropertiesFromEstimate(literal);
            shared.SetScopeInfo((ScopeInfo)literal.scope().scope_info()!);
            shared.UpdateFunctionMapIndex();
        }

        /// <summary>InstallUnoptimizedCode + UpdateSharedFunctionFlagsAfterCompilation.</summary>
        static void InstallUnoptimizedCode(Isolate isolate, UnoptimizedCompilationInfo info, SharedFunctionInfo shared,
            FunctionLiteral literal)
        {
            // If the function failed asm-wasm compilation, mark asm_wasm as broken
            // to ensure we don't try to compile as asm-wasm (V8 14.7).
            if (literal.scope().IsAsmModule()) shared.IsAsmWasmBroken = true;

            shared.FeedbackMetadata = FeedbackMetadata.New(info.feedback_vector_spec());

            UpdateSharedFunctionFlagsAfterCompilation(shared, literal);

            // InstallBytecodeArray.
            shared.FunctionData = info.bytecode_array();
            shared.BuiltinId = Builtin.NoBuiltinId;
        }

        /// <summary>
        /// Reports the parser's pending error as a SyntaxError at its location
        /// (PendingCompilationErrorHandler::ReportErrors / ThrowPendingError), or
        /// a stack overflow. Always throws.
        /// </summary>
        static void ReportPendingMessages(Isolate isolate, ParseInfo parseInfo, Script script)
        {
            PendingCompilationErrorHandler handler = parseInfo.pending_error_handler();
            if (handler.stack_overflow() || !handler.has_pending_error())
            {
                isolate.StackOverflow();
                return;
            }
            PendingCompilationErrorHandler.MessageDetails details = handler.error_details();
            int count = details.ArgCount();
            var args = new JSValue[count];
            for (int i = 0; i < count; i++)
            {
                string? arg = details.ArgString(i);
                args[i] = arg is null ? JSValue.Undefined : isolate.Factory.NewStringFromUtf16(arg);
            }
            JSObject error = isolate.Factory.NewSyntaxError(details.message(), args);
            isolate.ThrowAt(error, new MessageLocation(script, details.start_pos(), details.end_pos()));
        }

        // ---- Lazy compilation ----------------------------------------------------------------------

        /// <summary>Runtime_CompileLazy: compiles the function's SharedFunctionInfo if needed.</summary>
        public static bool CompileLazy(Isolate isolate, JSFunction function)
        {
            SharedFunctionInfo shared = function.Shared;
            if (!shared.IsCompiled && !Compile(isolate, shared)) return false;
            JSFunctionFeedback.InitializeFeedbackCell(isolate, function, true);
            return true;
        }

        /// <summary>Compiles the function or throws its SyntaxError (Compiler::Compile with KEEP_EXCEPTION).</summary>
        public static void CompileLazyOrThrow(Isolate isolate, JSFunction function) => CompileLazy(isolate, function);

        /// <summary>Compiler::Compile(isolate, shared_info).</summary>
        public static bool Compile(Isolate isolate, SharedFunctionInfo shared)
        {
            if (shared.IsCompiled) return true;
#if V8SHARP_NATIVE_HEAP
            // The syntax tree and the bytecode builders keep references the collector cannot see.
            using var noCollection = new Ref.NoCollectionScope();
#endif
            if (!RuntimeHelpers.TryEnsureSufficientExecutionStack()) isolate.StackOverflow();

            Script script = shared.Script!;
            UnoptimizedCompileFlags flags = UnoptimizedCompileFlags.ForFunctionCompile(ParsingFlagsFor(isolate), DetailsOf(shared),
                DetailsOf(isolate, script));
            ParseInfo parseInfo = NewParseInfo(isolate, flags);

            if (shared.FunctionData is UncompiledData { PreparseData: PreparseData preparseData })
            {
                parseInfo.set_consumed_preparse_data(ConsumedPreparseData.For(preparseData));
            }

            // Parse and update ParseInfo with the results.
            if (!ParsingEntry.ParseAny(parseInfo, new ParsingSharedFunctionInfo(shared)))
            {
                ReportPendingMessages(isolate, parseInfo, script);
            }

            var heap = new CompilerHeap(isolate, script);
            if (!IterativelyExecuteAndFinalizeUnoptimizedCompilationJobs(isolate, parseInfo, heap, shared.IsAsmWasmBroken))
            {
                ReportPendingMessages(isolate, parseInfo, script);
            }
            ReportWarnings(isolate, parseInfo, script);
            return shared.IsCompiled;
        }

        // ---- eval and dynamic functions -------------------------------------------------------------------

        /// <summary>Compiler::GetFunctionFromEval.</summary>
        public static JSFunction GetFunctionFromEval(Isolate isolate, JSString source, SharedFunctionInfo outerInfo,
            Context context, LanguageMode languageMode, ParseRestriction restriction, int parametersEndPos, int evalPosition)
        {
            // The cache lookup key needs to be aware of the separation between the
            // parameters and the body to prevent this valid invocation:
            //   Function("", "function anonymous(\n/**/) {\n}");
            // from adding an entry that falsely approves this invalid invocation:
            //   Function("\n/**/) {\nfunction anonymous(", "}");
            // The actual eval_position for indirect eval and CreateDynamicFunction
            // is unused (just 0), which means it's an available field to use to indicate
            // this separation. But to make sure we're not causing other false hits, we
            // negate the scope position.
            int evalCachePosition = evalPosition;
            if (restriction == ParseRestriction.ONLY_SINGLE_FUNCTION_LITERAL &&
                parametersEndPos != Globals.kNoSourcePosition)
            {
                // use the parameters_end_pos as the eval_position in the eval cache.
                evalCachePosition = -parametersEndPos;
            }
            CompilationCacheEval? cache = CompilationCacheEval.For(isolate);
            string? sourceString = null;
            CompilationCacheEval.Key cacheKey = default;
            if (cache is not null)
            {
                sourceString = source.ToString();
                cacheKey = CompilationCacheEval.KeyOf(source, sourceString, outerInfo, languageMode, evalCachePosition);
                if (cache.Lookup(cacheKey, sourceString) is { } cached)
                {
                    JSFunction cachedResult = isolate.Factory.NewFunction(cached, context);
                    JSFunctionFeedback.InitializeFeedbackCell(isolate, cachedResult, false);
                    return cachedResult;
                }
            }

            Script script = isolate.Factory.NewScript(source);
            if (sourceString is not null) script.SetSourceString(sourceString);
            script.Compilation = Script.CompilationType.Eval;
            script.EvalFromShared = outerInfo;
            if (evalPosition == Globals.kNoSourcePosition)
            {
                // If the position is missing, attempt to get the code offset by
                // walking the stack. Do not translate the code offset into source
                // position, but store it as negative value for lazy translation.
                evalPosition = 0;
                if (Interpreter.InterpreterFrames.TopInterpretedFunction(isolate, out int pc) is { } caller)
                {
                    script.EvalFromShared = caller.Shared;
                    evalPosition = -pc;
                }
            }
            script.EvalFromPosition = evalPosition;
            if (outerInfo.Script is { } outerScript)
            {
                script.OriginOptionsIsSharedCrossOrigin = outerScript.OriginOptionsIsSharedCrossOrigin;
            }

            UnoptimizedCompileFlags flags = UnoptimizedCompileFlags.ForToplevelCompile(ParsingFlagsFor(isolate), script.Id,
                true, languageMode, REPLMode.No, ScriptType.Classic, isolate.Flags.lazy_eval);
            flags.set_is_eval(true);
            flags.set_parse_restriction(restriction);
            ParseInfo parseInfo = NewParseInfo(isolate, flags);
            parseInfo.set_parameters_end_pos(parametersEndPos);

            ScopeInfo? outerScopeInfo = context.IsNativeContext ? null : context.ScopeInfo;
            SharedFunctionInfo shared = CompileToplevel(isolate, parseInfo, script, outerScopeInfo);
            JSFunction result = isolate.Factory.NewFunction(shared, context);
            JSFunctionFeedback.InitializeFeedbackCell(isolate, result, false);
            if (cache is not null && parseInfo.allow_eval_cache() && !flags.block_coverage_enabled())
            {
                cache.Put(cacheKey, sourceString!, shared);
            }
            return result;
        }

        /// <summary>
        /// Runtime_ResolvePossiblyDirectEval: args = [callee, source, outer function,
        /// language mode, eval scope position, eval position].
        /// </summary>
        public static JSValue ResolvePossiblyDirectEval(Isolate isolate, ReadOnlySpan<JSValue> args)
        {
            JSValue callee = args[0];

            // If "eval" didn't refer to the original GlobalEval, it's not a
            // direct call to eval.
            if (!ReferenceEquals(callee.HeapObjectOrNull, isolate.NativeContext.GlobalEvalFun)) return callee;

            var languageMode = (LanguageMode)(int)args[3].Number;
            SharedFunctionInfo outerInfo = args[2].As<JSFunction>().Shared;
            return CompileGlobalEval(isolate, args[1], outerInfo, languageMode, (int)args[5].Number);
        }

        /// <summary>CompileGlobalEval (runtime-compiler.cc).</summary>
        static JSValue CompileGlobalEval(Isolate isolate, JSValue sourceObject, SharedFunctionInfo outerInfo,
            LanguageMode languageMode, int evalPosition)
        {
            NativeContext nativeContext = isolate.NativeContext;

            // Check if native context allows code generation from
            // strings. Throw an exception if it doesn't.
            JSString? source = Builtins.BuiltinsGlobal.ValidateDynamicCompilationSource(isolate, nativeContext, sourceObject,
                out bool unknownObject);
            // If the argument is an unhandled string time, bounce to GlobalEval.
            if (unknownObject) return nativeContext.GlobalEvalFun;
            if (source is null)
            {
                return isolate.Throw(isolate.Factory.NewEvalError(MessageTemplate.CodeGenFromStrings,
                    Builtins.BuiltinsGlobal.ErrorMessageForCodeGenerationFromStrings(isolate, nativeContext)));
            }

            // Deal with a normal eval call with a string argument. Compile it
            // and return the compiled function bound in the local context.
            Context context = isolate.Context!;
            return GetFunctionFromEval(isolate, source, outerInfo, context, languageMode, ParseRestriction.NO_PARSE_RESTRICTION,
                Globals.kNoSourcePosition, evalPosition);
        }

        /// <summary>Compiler::GetFunctionFromValidatedString: code compiled in the native context.</summary>
        public static JSFunction GetFunctionFromValidatedString(Isolate isolate, NativeContext nativeContext, JSString source,
            ParseRestriction restriction, int parametersEndPos)
        {
            // Compile source string in the native context.
            SharedFunctionInfo outerInfo = nativeContext.EmptyFunction.Shared;
            using (isolate.EnterContext(nativeContext))
            {
                return GetFunctionFromEval(isolate, source, outerInfo, nativeContext, LanguageMode.Sloppy, restriction,
                    parametersEndPos, Globals.kNoSourcePosition);
            }
        }

        /// <summary>The compiler entry points of the dynamic function builtins (new Function, indirect eval).</summary>
        sealed class DynamicFunctionCompiler : IDynamicFunctionCompiler
        {
            public static readonly DynamicFunctionCompiler Instance = new();

            public JSFunction GetFunctionFromString(Isolate isolate, NativeContext nativeContext, JSString source,
                int parametersEndPos, bool isCodeLike)
            {
                // Compiler::GetFunctionFromString: ValidateDynamicCompilationSource,
                // then GetFunctionFromValidatedString, which throws the EvalError
                // for a null (disallowed) source.
                JSString? validated = Builtins.BuiltinsGlobal.ValidateDynamicCompilationSource(isolate, nativeContext, source, out _);
                if (validated is null)
                {
                    isolate.Throw(isolate.Factory.NewEvalError(MessageTemplate.CodeGenFromStrings,
                        Builtins.BuiltinsGlobal.ErrorMessageForCodeGenerationFromStrings(isolate, nativeContext)));
                }
                return GetFunctionFromValidatedString(isolate, nativeContext, validated!, ParseRestriction.ONLY_SINGLE_FUNCTION_LITERAL,
                    parametersEndPos);
            }

            JSFunction IDynamicFunctionCompiler.GetFunctionFromValidatedString(Isolate isolate, NativeContext nativeContext,
                JSString source, ParseRestriction restriction, int parametersEndPos) =>
                Compiler.GetFunctionFromValidatedString(isolate, nativeContext, source, restriction, parametersEndPos);
        }

        /// <summary>RenderCallSite's reparse + CallPrinter (messages.cc).</summary>
        sealed class CompilerCallPrinter : ICallPrinter
        {
            public static readonly CompilerCallPrinter Instance = new();

            public CallPrinterResult Print(Isolate isolate, SharedFunctionInfo shared, int position, bool spreadErrorInArgs)
            {
                if (shared.Script is null) return new CallPrinterResult { CallSite = "" };
                UnoptimizedCompileFlags flags = UnoptimizedCompileFlags.ForFunctionCompile(ParsingFlagsFor(isolate),
                    DetailsOf(shared), DetailsOf(isolate, shared.Script));
                flags.set_is_reparse(true);
                ParseInfo info = NewParseInfo(isolate, flags);
                if (!ParsingEntry.ParseAny(info, new ParsingSharedFunctionInfo(shared)))
                {
                    return new CallPrinterResult { CallSite = "", DestructuringPropertyPosition = -1, DestructuringValuePosition = -1,
                        SpreadArgPosition = -1 };
                }
                var printer = new CallPrinter(shared.IsUserJavaScript(),
                    spreadErrorInArgs ? CallPrinter.SpreadErrorInArgsHint.kErrorInArgs : CallPrinter.SpreadErrorInArgsHint.kNoErrorInArgs);
                string callSite = printer.Print(info.literal()!, position);
                ObjectLiteralProperty? prop = printer.destructuring_prop();
                Assignment? assignment = printer.destructuring_assignment();
                Expression? spreadArg = printer.spread_arg();
                string? propertyName = null;
                if (prop is not null && prop.key().IsPropertyName())
                {
                    propertyName = prop.key().AsLiteral()!.AsRawPropertyName().Value;
                }
                return new CallPrinterResult
                {
                    CallSite = callSite,
                    Hint = (CallPrinterErrorHint)(int)printer.GetErrorHint(),
                    IsDestructuring = assignment is not null,
                    DestructuringPropertyName = propertyName,
                    DestructuringPropertyPosition = prop is not null ? prop.key().position() : -1,
                    DestructuringValuePosition = assignment is not null ? assignment.value().position() : -1,
                    SpreadArgPosition = spreadArg is not null ? spreadArg.position() : -1,
                };
            }
        }
    }
}

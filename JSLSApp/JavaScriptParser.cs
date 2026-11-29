using JSLSApp.LspTypes;
using JSLSApp.Syntax;
using System.Buffers;

namespace JSLSApp;

public struct ScopeUndoEntry
{
    public int IdentifierHash;
    public bool ExistedBefore;
    public SyntaxNode PreviousNode; // Null if ExistedBefore is false
}

/// <summary>
/// Current intention is 1 parser instance per document.
/// This is possibly GC heavy design.
/// But I'm thinking I'll only have an instance for an "open" file.
/// And that the parser would understand the edits made to the document to re-parse the document quickly.
/// And if needed, a CompilationUnit would be the representation of the document semantically,
/// and this CompilationUnit would exist independent of a file being "open".
/// </summary>
public class JavaScriptParser
{
    private static readonly SearchValues<byte> s_singleQuoteSearch = SearchValues.Create([(byte)'\'', (byte)'\\', (byte)'\n', (byte)'\r']);
    private static readonly SearchValues<byte> s_doubleQuoteSearch = SearchValues.Create([(byte)'"', (byte)'\\', (byte)'\n', (byte)'\r']);
    private static readonly SearchValues<byte> s_backtickSearch = SearchValues.Create([(byte)'`', (byte)'\\', (byte)'\n', (byte)'\r']);

    private static readonly SearchValues<byte> s_whitespaceSearch = SearchValues.Create([(byte)' ', (byte)'\t', (byte)'\n', (byte)'\v', (byte)'\f', (byte)'\r']);

    private static readonly byte[] s_isIdentifierChar = CreateIdentifierLookupTable();

    private static byte[] CreateIdentifierLookupTable()
    {
        byte[] table = new byte[256];
        for (int i = '0'; i <= '9'; i++) table[i] = 1;
        for (int i = 'A'; i <= 'Z'; i++) table[i] = 1;
        for (int i = 'a'; i <= 'z'; i++) table[i] = 1;
        table['_'] = 1;
        // Tip: Add table['$'] = 1; here if you ever want full JS '$' identifier support
        return table;
    }

    private static readonly SyntaxKind[] s_singleCharTokenKinds = CreateSingleCharTokenTable();

    private static SyntaxKind[] CreateSingleCharTokenTable()
    {
        var table = new SyntaxKind[256];
        table['('] = SyntaxKind.OpenParenthesisToken;
        table[')'] = SyntaxKind.CloseParenthesisToken;
        table['{'] = SyntaxKind.OpenBraceToken;
        table['}'] = SyntaxKind.CloseBraceToken;
        table['['] = SyntaxKind.OpenSquareToken;
        table[']'] = SyntaxKind.CloseSquareToken;
        table['='] = SyntaxKind.EqualsToken;
        table[','] = SyntaxKind.CommaToken;
        table[';'] = SyntaxKind.SemicolonToken;
        table['<'] = SyntaxKind.OpenAngleToken;
        table['>'] = SyntaxKind.CloseAngleToken;
        table['&'] = SyntaxKind.AmpersandToken;
        table['.'] = SyntaxKind.PeriodToken;
        table['|'] = SyntaxKind.PipeToken;
        table[':'] = SyntaxKind.ColonToken;
        table['+'] = SyntaxKind.PlusToken;
        table['-'] = SyntaxKind.MinusToken;
        table['*'] = SyntaxKind.StarToken;
        table['^'] = SyntaxKind.CaretToken;
        table['%'] = SyntaxKind.PercentToken;
        table['$'] = SyntaxKind.DollarSignToken;
        table['#'] = SyntaxKind.PoundToken;
        table['@'] = SyntaxKind.AtToken;
        table['!'] = SyntaxKind.BangToken;
        return table;
    }

    private Stack<ClassDeclarationNode> _classDeclarationContextStack = new();

    private JavaScriptDocument _doc;
    private readonly JavaScriptWorkspace _javaScriptWorkspace;
    private int _pos = 0;
    private int _posOfPreviousNode = 0;
    private int _indexLine = 0;
    private int _indexChar = 0;

    // The Undo Stack. It tracks what needs to be restored when a scope exits.
    // We store a list of actions (or previous states) for each scope level.
    private readonly Stack<List<ScopeUndoEntry>> _undoStack = new();

    public byte[] SyntaxHighlightByteList { get => _syntaxHighlightByteList; set => _syntaxHighlightByteList = value; }

    /// <summary>
    /// null! => the parse function is immediately constructed.
    /// 
    /// ====
    /// 
    /// TODO: Are you certain this tends to be the local scope specifically?...
    /// ...I'm thinking based on some text you can match to some locally defined/declared node...
    /// ...but maybe this would more-so imply every available defined/declared node i.e.: the ones in parent scopes?
    /// 
    /// TODO: probably just have 1 dictionary active ever as you go for the instant lookups rather than per scope. (i.e.: you'd prob just update this as you move through the scopes and overwrite older scopes with the???
    /// maybe if shadow you move shadow'd to a list of shadow'd nodes or maybe a stack? and then you can resotre the shadow'd node when you out of the scope that did the shadow.
    /// </summary>
    public Dictionary<int, SyntaxNode> _lexicalScope = null!;

    public string DebugString => $"pos=>{_pos} | (line,char)=>({_indexLine},{_indexChar})\n";
    private List<FunctionDefinitionSyntax> _functionDefinitionStartPositionList = new();
    
    private byte[] _syntaxHighlightByteList = new byte[0];
    /// <summary>
    /// TODO: Perhaps storing the _indexLine prior to invoking Lex and then checking if it changed is equivalent functionality with less overhead.
    /// </summary>
    private bool _seenLineEnd_flagForStringsAndComments;

    /// <summary>
    /// _peekToken is also used for temporary storage, when the boolean '_peekTokenExists' is false.
    /// </summary>
    private SyntaxToken _peekToken;
    private SyntaxKind _previousTokenSyntaxKind;
    /// <summary>
    /// TODO: Probably don't do this but I want 'this.apple' to work so I can feel at peace.
    /// </summary>
    private SyntaxKind _previousPreviousTokenSyntaxKind;
    private bool _peekTokenExists;

    /// <summary>
    /// These are not cleared between lex invocations, if you lex an identifier token then a number token you'll still have the hash of the identifier token in here.
    /// 
    /// Additionally if you lex a keyword you'll get the keyword's hash in this variable.
    /// Since you already have to track whether it was your Lex invocation that wrote to this the idea that a keyword writes to it
    /// feels sensible because blind reading of this is already known to be unreliable.
    /// </summary>
    private int _identifierHash;
    /// <summary>
    /// These are not cleared between lex invocations, if you lex an identifier token then a number token you'll still have the hash of the identifier token in here.
    /// 
    /// Additionally if you lex a keyword you'll get the keyword's hash in this variable.
    /// Since you already have to track whether it was your Lex invocation that wrote to this the idea that a keyword writes to it
    /// feels sensible because blind reading of this is already known to be unreliable.
    /// </summary>
    private int _peekIdentifierHash;


    public ref Scope _globalScope => ref _globalNode.GetScope();

    /// <summary>
    /// null! => the parse function is immediately constructed.
    /// </summary>
    private GlobalNode _globalNode = null!;

    /// <summary>
    /// null! => the parse function is immediately constructed.
    /// </summary>
    public SyntaxNode _currentScopeProvider = null!;
    public ref Scope _currentScope => ref _currentScopeProvider.GetScope();

    /// <summary>
    /// Order matters thus <see cref="_pendingVariableDeclarationNodeList"/>
    /// </summary>
    public Dictionary<int, VariableDeclarationNode> _pendingVariableDeclarationNodeDictionary = new();
    /// <summary>
    /// Order of the pending variables matters (and all must be accounted for) thus this exists in addition to the <see cref="_pendingVariableDeclarationNodeDictionary"/>
    /// </summary>
    public List<VariableDeclarationNode> _pendingVariableDeclarationNodeList = new();

    public JavaScriptParser(JavaScriptDocument doc, JavaScriptWorkspace javaScriptWorkspace)
    {
        _doc = doc;
        _javaScriptWorkspace = javaScriptWorkspace;
    }

    public SyntaxToken PeekToken()
    {
        if (_peekTokenExists)
        {
            return _peekToken;
        }
        _peekTokenExists = true; // This comes first so the Lexer knows to set the _peekIdentifierHash;
        while ((_peekToken = Lex()).SyntaxKind == SyntaxKind.WhitespaceToken || _peekToken.SyntaxKind == SyntaxKind.MultiLineCommentToken || _peekToken.SyntaxKind == SyntaxKind.SingleLineCommentToken);
        return _peekToken;
    }

    public SyntaxToken ConsumePeekToken()
    {
        _peekTokenExists = false;
        _identifierHash = _peekIdentifierHash;
        return _peekToken;
    }

    public SyntaxToken NextToken()
    {
        _peekTokenExists = false;
        // Using _peekToken for temporary storage, the boolean '_peekTokenExists' is still false.
        while ((_peekToken = Lex()).SyntaxKind == SyntaxKind.WhitespaceToken || _peekToken.SyntaxKind == SyntaxKind.MultiLineCommentToken || _peekToken.SyntaxKind == SyntaxKind.SingleLineCommentToken) ;
        return _peekToken;
    }

    public SyntaxToken Defensive_SkipUntil_LexFor_OrEof(SyntaxKind syntaxKind)
    {
        _peekTokenExists = false;
        // Using _peekToken for temporary storage, the boolean '_peekTokenExists' is still false.
        while ((_peekToken = Lex()).SyntaxKind != syntaxKind)
        {
            if (_peekToken.SyntaxKind == SyntaxKind.EndOfFileToken)
                break;
        }
        return _peekToken;
    }

    public JavaScriptCompilationUnit Parse()
    {
        // TODO: Lexical scope might need to be set to null after the parse idk. It's gonna hold the global definitions.

        Program._activeParser = this;

        _globalNode = new GlobalNode(0, 0);
        OpenScope(_globalNode, 0);
        _lexicalScope = new();

        _syntaxHighlightByteList = new byte[_doc.Count];

        _doc.HasBeenParsedAtLeastOnce = true;

        while (_pos < _doc.Count)
        {
            SyntaxToken token;
            if (_peekTokenExists)
            {
                token = ConsumePeekToken();
            }
            else
            {
                token = NextToken();
            }
            switch (token.SyntaxKind)
            {
                case SyntaxKind.EndOfFileToken:
                    goto exitOuterWhileLoop;
                case SyntaxKind.FunctionKeywordToken:
                    ParseFunctionDefinitionNode(default, false);
                    break;
                case SyntaxKind.ClassKeywordToken:
                    ParseClassDefinitionNode();
                    break;
                case SyntaxKind.ConstructorKeywordToken:
                    ParseConstructorDefinitionNode(token);
                    break;
                case SyntaxKind.ImportKeywordToken:
                    ParseImportNode();
                    break;
                case SyntaxKind.IdentifierToken:
                    if (_currentScope.Type == BodyKind.ClassBody &&
                        PeekToken().SyntaxKind == SyntaxKind.OpenParenthesisToken)
                    {
                        ParseFunctionDefinitionNode(token, true);
                    }
                    else
                    {
                        ParseAssumedReference(token);
                    }
                    // TODO: 'this' keyword.
                    break;
                case SyntaxKind.StringToken:
                    if (_seenLineEnd_flagForStringsAndComments)
                    {
                    }
                    break;
                case SyntaxKind.CloseBraceToken:
                    var distanceFromPreviousNode = (_pos - 1/*tokenLength*/) - _posOfPreviousNode;
                    if (_currentScope.AttemptEndScope(distanceFromPreviousNode, token.SyntaxKind) && _currentScope.ParentScopeProvider is not null)
                    {
                        _posOfPreviousNode = (_pos - 1/*tokenLength*/);
                        CloseScope();
                    }
                    break;
                case SyntaxKind.IfKeywordToken:
                    ParseIfStatement();
                    break;
                case SyntaxKind.ElseKeywordToken:
                    // TODO: Don't just eat these without connecting the entire flow of the if/elseif/else
                    if (PeekToken().SyntaxKind == SyntaxKind.IfKeywordToken)
                    {
                        // 'else if'
                        ConsumePeekToken();
                        ParseIfStatement();
                        break;
                    }
                    // 'else' hit this
                    ParseElseStatement();
                    break;
                case SyntaxKind.ForKeywordToken:
                    ParseForStatement();
                    break;
                case SyntaxKind.OpenBraceToken:
                    ParseBlockNode(token);
                    break;
                case SyntaxKind.LetKeywordToken:
                case SyntaxKind.ConstKeywordToken:
                case SyntaxKind.VarKeywordToken:
                    ParseVariableDeclaration(token);
                    break;
                case SyntaxKind.ThisKeywordToken:
                    ParseThisKeyword(token);
                    break;
                case SyntaxKind.WhitespaceToken:
                    break;
            }
            _previousPreviousTokenSyntaxKind = _previousTokenSyntaxKind;
            _previousTokenSyntaxKind = token.SyntaxKind;
        }

        exitOuterWhileLoop:
        Program._activeParser = null;
        return new JavaScriptCompilationUnit(_functionDefinitionStartPositionList, _globalNode, _lexicalScope);
    }


    private void OpenScope(SyntaxNode scopeProviderNode, int tokenLength)
    {
        ref var scope = ref scopeProviderNode.GetScope();
        var distanceFromPreviousNode = (_pos - tokenLength) - _posOfPreviousNode;
        scope.SetStart(distanceFromPreviousNode);
        _posOfPreviousNode = (_pos - tokenLength);
        scope.ParentScopeProvider = _currentScopeProvider;
        scope.BodyList = new();
        _currentScopeProvider = scopeProviderNode;

        // Push a new bucket to track changes for this specific scope level
        // TODO: This new list per scope isn't as bad as the dictionary was most importantly because the list is only a temporary object that isn't tied to the scope reference...
        // ...but I would still probably want to get rid of this allocation long term...
        // ...(i.e.: they both had an allocation but this new list won't clog up GC for the entire length of the Scope object's existence)...
        // ...and I intend to keep the scope objects around so this is good.
        if (scopeProviderNode != _globalNode)
        {
            _undoStack.Push(new List<ScopeUndoEntry>());
        }
    }

    private void CloseScope()
    {
        if (_undoStack.Count == 0) return; // GlobalScope doesn't make a ScopeUndoEntry

        if (_currentScopeProvider.SyntaxKind == SyntaxKind.ClassDeclarationNode)
        {
            _classDeclarationContextStack.Pop();
        }

        if (_currentScope.ParentScopeProvider is not null) // GlobalScope has a null Parent
        {
            _currentScopeProvider = _currentScope.ParentScopeProvider;
        }

        // Pop the undo log for the scope we are leaving
        var undoList = _undoStack.Pop();

        // Roll back the changes in reverse order
        for (int i = undoList.Count - 1; i >= 0; i--)
        {
            var entry = undoList[i];
            if (entry.ExistedBefore)
            {
                // Restore the shadowed variable from the parent scope
                _lexicalScope[entry.IdentifierHash] = entry.PreviousNode;
            }
            else
            {
                // It was a brand new variable local to this scope; remove it entirely
                _lexicalScope.Remove(entry.IdentifierHash);
            }
        }
    }

    public void DeclareVariable(int identifierHash, SyntaxNode node)
    {
        // 1. Record the current state before we overwrite/shadow anything
        var entry = new ScopeUndoEntry { IdentifierHash = identifierHash };

        if (_lexicalScope.TryGetValue(identifierHash, out var oldNode))
        {
            entry.ExistedBefore = true;
            entry.PreviousNode = oldNode; // Capture the shadowed node
        }
        else
        {
            entry.ExistedBefore = false;
        }

        // Log this change to the current scope's undo list
        if (_undoStack.Count > 0)
        {
            _undoStack.Peek().Add(entry);
        }

        // 2. Perform the actual declaration/shadowing
        _lexicalScope[identifierHash] = node;

        _currentScope.CountOfChildrenThatAreDefinitions++;
    }

    /// <summary>
    /// Returns 'true' if successfully found the definition, otherwise false.
    /// </summary>
    private bool ParseAssumedReference(SyntaxToken token)
    {
        var identifierHash = _identifierHash;
        if (_lexicalScope.TryGetValue(identifierHash, out var definition))
        {
            var variableReferenceNode = new VariableReferenceNode((_pos - token.Length) - _posOfPreviousNode, token.Length, definition);
            _posOfPreviousNode = _pos - token.Length;
            variableReferenceNode.GetIdentifierHash() = identifierHash;
            _currentScope.BodyList.Add(variableReferenceNode);
            return true;
        }

        return false;
    }
    
    private void ParseAssumedReference_PENDING(SyntaxToken token)
    {
        var identifierHash = _identifierHash;
        if (_pendingVariableDeclarationNodeDictionary.TryGetValue(identifierHash, out var definition))
        {
            var variableReferenceNode = new VariableReferenceNode((_pos - token.Length) - _posOfPreviousNode, token.Length, definition);
            _posOfPreviousNode = _pos - token.Length;
            variableReferenceNode.GetIdentifierHash() = identifierHash;
            _currentScope.BodyList.Add(variableReferenceNode);
        }
    }

    private void ParseVariableDeclaration(SyntaxToken token, bool isPending = false)
    {
        /*
        TODO: How do you say it... "implicit global variable declaration"? Lacking let,var,const when defining a variable that isn't defined.
        */
        var identifierToken = PeekToken();
        if (identifierToken.SyntaxKind == SyntaxKind.IdentifierToken)
        {
            ConsumePeekToken();
            var variableDeclarationNode = new VariableDeclarationNode((_pos - identifierToken.Length) - _posOfPreviousNode, identifierToken.Length, _currentScopeProvider);
            _posOfPreviousNode = _pos - identifierToken.Length;
            var identifierHash = _identifierHash;
            variableDeclarationNode.GetIdentifierHash() = identifierHash;

            if (isPending)
            {
                _pendingVariableDeclarationNodeDictionary.TryAdd(identifierHash, variableDeclarationNode);
                _pendingVariableDeclarationNodeList.Add(variableDeclarationNode);
            }
            else
            {
                _currentScope.BodyList.Add(variableDeclarationNode);
                DeclareVariable(identifierHash, variableDeclarationNode);
            }
        }
    }

    private void ParseThisKeyword(SyntaxToken thisToken)
    {
        var token = PeekToken();
        if (token.SyntaxKind != SyntaxKind.PeriodToken)
            return;
        _ = ConsumePeekToken();

        var identifierToken = PeekToken();
        if (identifierToken.SyntaxKind == SyntaxKind.IdentifierToken && _classDeclarationContextStack.Count > 0)
        {
            ConsumePeekToken();

            var identifierHash = _identifierHash;
            var classDeclarationContext = _classDeclarationContextStack.Peek();
            if (!classDeclarationContext.ClassFieldDeclarationMap.ContainsKey(identifierHash))
            {
                var variableDeclarationNode = new VariableDeclarationNode(0, identifierToken.Length, _currentScopeProvider);
                classDeclarationContext.ClassFieldDeclarationMap.Add(identifierHash, new ClassFieldDeclaration
                {
                    Links = 1,
                    DeclarationNode = variableDeclarationNode
                });
            }
        }
    }

    private void ParseImportNode()
    {
        return;
    }

    public void ParseIfStatement()
    {
        var token = PeekToken();
        if (token.SyntaxKind != SyntaxKind.OpenParenthesisToken)
            return;
        _ = ConsumePeekToken();
        // ----

        while (true)
        {
            token = NextToken();
            switch (token.SyntaxKind)
            {
                case SyntaxKind.IdentifierToken:
                    ParseAssumedReference(token);
                    break;
                case SyntaxKind.CloseParenthesisToken:
                case SyntaxKind.EndOfFileToken:
                    goto exitWhileLoop;
            }
        }
        exitWhileLoop:


        token = PeekToken();
        if (token.SyntaxKind != SyntaxKind.OpenBraceToken)
            return;
        _ = ConsumePeekToken();
        var openBraceToken = token;
        var ifStatementNode = new IfStatementNode((_pos - token.Length) - _posOfPreviousNode, 0);
        _posOfPreviousNode = _pos - token.Length;
        _currentScope.BodyList.Add(ifStatementNode);
        OpenScope(ifStatementNode, 1);
    }

    public void ParseElseStatement()
    {
        var token = PeekToken();
        if (token.SyntaxKind != SyntaxKind.OpenBraceToken)
            return;
        _ = ConsumePeekToken();
        var openBraceToken = token;
        var ifStatementNode = new IfStatementNode((_pos - token.Length) - _posOfPreviousNode, 0);
        _posOfPreviousNode = _pos - token.Length;
        _currentScope.BodyList.Add(ifStatementNode);
        OpenScope(ifStatementNode, 1);
    }

    public void ParseForStatement()
    {
        var token = PeekToken();
        if (token.SyntaxKind != SyntaxKind.OpenParenthesisToken)
            return;
        _ = ConsumePeekToken();
        // ----

        var unmatchedOpenParenthesisCount = 1;

        while (true)
        {
            token = NextToken();
            switch (token.SyntaxKind)
            {
                case SyntaxKind.LetKeywordToken:
                case SyntaxKind.ConstKeywordToken:
                case SyntaxKind.VarKeywordToken:
                    ParseVariableDeclaration(token, isPending: true);
                    break;
                case SyntaxKind.IdentifierToken:
                    if (!ParseAssumedReference(token))
                    {
                        ParseAssumedReference_PENDING(token);
                    }
                    break;
                case SyntaxKind.OpenParenthesisToken:
                    unmatchedOpenParenthesisCount++;
                    break;
                case SyntaxKind.CloseParenthesisToken:
                    if (--unmatchedOpenParenthesisCount <= 0)
                    {
                        goto exitWhileLoop;
                    }
                    break;
                case SyntaxKind.EndOfFileToken:
                    goto exitWhileLoop;
            }
        }
        exitWhileLoop:

        token = PeekToken();
        if (token.SyntaxKind == SyntaxKind.OpenBraceToken)
        {
            _ = ConsumePeekToken();
            var openBraceToken = token;
            var forStatementNode = new ForStatementNode((_pos - token.Length) - _posOfPreviousNode, 0);
            _posOfPreviousNode = _pos - token.Length;
            _currentScope.BodyList.Add(forStatementNode);
            OpenScope(forStatementNode, 1);
            CopyPendingDefinitionsToCurrentScope_DOES_NOT_CLEAR_PENDING();
        }

        CopyPendingDefinitionsToCurrentScope_CLEAR();
    }

    public void ParseBlockNode(SyntaxToken openBraceToken)
    {
        var blockNode = new BlockNode((_pos - openBraceToken.Length) - _posOfPreviousNode, 0);
        _posOfPreviousNode = _pos - openBraceToken.Length;
        _currentScope.BodyList.Add(blockNode);
        OpenScope(blockNode, 1);
    }

    public void ParseFunctionDefinitionNode(SyntaxToken identifierToken, bool identifierTokenExists)
    {
        // TODO: if (!identifierTokenExists) then you have a 'function' keyword defined function...
        // ...otherwise you have a function defined within a class that doesn't have the 'function' keyword...
        // ...TODO: Why is the function defined within a class logic 1 character off (the ' - 1' whereas the 'function' keyword defined function doesn't need this?
        // TODO: You probably lex'd the braces and parentheses wrong.

        // TODO: idk this is wrong the identifierTokenExists thing ???

        var identifierHash = 0;

        if (!identifierTokenExists)
        {
            identifierToken = PeekToken();
            if (identifierToken.SyntaxKind != SyntaxKind.IdentifierToken)
                return;
            _ = ConsumePeekToken();
            identifierHash = _identifierHash;
        }

        if (!identifierTokenExists)
        {
            
        }
        else
        {
            identifierHash = _identifierHash;
        }

        //if (!identifierTokenExists)
        //{
        //    _functionDefinitionStartPositionList[^1].Name = str;
        //}
        
        var functionDeclarationNode = new FunctionDeclarationNode((_pos - identifierToken.Length) - _posOfPreviousNode, identifierToken.Length);
        _posOfPreviousNode = _pos - identifierToken.Length;
        _currentScope.BodyList.Add(functionDeclarationNode);

        functionDeclarationNode.GetIdentifierHash() = identifierHash;
        DeclareVariable(identifierHash, functionDeclarationNode);

        ParseFunctionArguments();
        ParseFunctionBody(functionDeclarationNode);
        CopyPendingDefinitionsToCurrentScope_CLEAR();
    }

    public void ParseFunctionArguments()
    {
        var token = PeekToken();
        if (token.SyntaxKind != SyntaxKind.OpenParenthesisToken)
            return;
        _ = ConsumePeekToken();
        // ----

        while (true)
        {
            var peekToken = PeekToken();
            switch (peekToken.SyntaxKind)
            {
                case SyntaxKind.IdentifierToken:
                    var identifierToken = ConsumePeekToken();
                    var variableDeclarationNode = new VariableDeclarationNode((_pos - identifierToken.Length) - _posOfPreviousNode, identifierToken.Length, parentScopeProvider: null);
                    _posOfPreviousNode = _pos - identifierToken.Length;
                    var identifierHash = _identifierHash;
                    variableDeclarationNode.GetIdentifierHash() = identifierHash;
                    _pendingVariableDeclarationNodeDictionary.TryAdd(identifierHash, variableDeclarationNode);
                    _pendingVariableDeclarationNodeList.Add(variableDeclarationNode);
                    break;
                case SyntaxKind.CommaToken:
                    _ = ConsumePeekToken();
                    break;
                default:
                    goto exitWhileLoop;
            }
        }

        exitWhileLoop:

        if (_peekToken.SyntaxKind != SyntaxKind.CloseParenthesisToken)
        {
            Defensive_SkipUntil_LexFor_OrEof(SyntaxKind.CloseParenthesisToken);
        }

        if (_peekToken.SyntaxKind == SyntaxKind.CloseParenthesisToken)
        {
            ConsumePeekToken();
        }
    }

    public void ParseFunctionBody(FunctionDeclarationNode functionDeclarationNode)
    {
        var token = PeekToken();
        if (token.SyntaxKind != SyntaxKind.OpenBraceToken)
            return;
        _ = ConsumePeekToken();
        var openBraceToken = token;
        OpenScope(functionDeclarationNode, 1);
        CopyPendingDefinitionsToCurrentScope_DOES_NOT_CLEAR_PENDING();
    }


    public void ParseClassDefinitionNode()
    {
        var token = PeekToken();
        if (token.SyntaxKind != SyntaxKind.IdentifierToken)
            return;
        _ = ConsumePeekToken();
        var identifierHash = _identifierHash;

        SyntaxHighlightByteList.SetSyntaxHighlighting(_pos - token.Length, token.Length, TrackedSyntaxKind.Type);

        var classDeclarationNode = new ClassDeclarationNode((_pos - token.Length) - _posOfPreviousNode, 0);
        _posOfPreviousNode = _pos - token.Length;
        _currentScope.BodyList.Add(classDeclarationNode);

        classDeclarationNode.GetIdentifierHash() = identifierHash;
        DeclareVariable(identifierHash, classDeclarationNode);
        _classDeclarationContextStack.Push(classDeclarationNode);

        ParseClassBody(classDeclarationNode);
    }

    public void ParseClassBody(ClassDeclarationNode classDeclarationNode)
    {
        var token = PeekToken();
        if (token.SyntaxKind != SyntaxKind.OpenBraceToken)
            return;
        _ = ConsumePeekToken();
        var openBraceToken = token;
        OpenScope(classDeclarationNode, 1);
    }

    public void ParseConstructorDefinitionNode(SyntaxToken constructorToken)
    {
        var functionDeclarationNode = new FunctionDeclarationNode((_pos - constructorToken.Length) - _posOfPreviousNode, constructorToken.Length);
        _posOfPreviousNode = _pos - constructorToken.Length;
        _currentScope.BodyList.Add(functionDeclarationNode);

        DeclareVariable(functionDeclarationNode.GetIdentifierHash(), functionDeclarationNode);

        ParseFunctionArguments();
        ParseFunctionBody(functionDeclarationNode);
        CopyPendingDefinitionsToCurrentScope_CLEAR();
    }

    /// <summary>
    /// DOES NOT CLEAR '_pendingVariableDeclarationNodeDictionary'
    /// This is to ensure a habit of not just covering the happy path.
    /// You need to clear whether you've used them or not.
    /// So you really ought to just have the code converge to a single clear statement if the syntax might've populated the pending.
    /// (or duplicate the clear yourself if the code cannot converge reasonably).
    /// 
    /// 
    /// 'OpenScope(forStatementNode, openBraceToken.Position);' prior to invoking.
    /// 
    /// <see cref="CopyPendingDefinitionsToCurrentScope_CLEAR"/>
    /// </summary>
    public void CopyPendingDefinitionsToCurrentScope_DOES_NOT_CLEAR_PENDING()
    {
        foreach (var variableDeclarationNode in _pendingVariableDeclarationNodeList)
        {
            variableDeclarationNode.ParentScopeProvider = _currentScopeProvider;
            _currentScope.BodyList.Add(variableDeclarationNode);
            DeclareVariable(variableDeclarationNode.GetIdentifierHash(), variableDeclarationNode);
        }
    }
    
    public void CopyPendingDefinitionsToCurrentScope_CLEAR()
    {
        _pendingVariableDeclarationNodeList.Clear();
        _pendingVariableDeclarationNodeDictionary.Clear();
    }

    /// <summary>
    /// TODO: maybe change to one of these 3 options instead of hardcoding the byte with a single line comment containing the letter
    /// - [ ] case (byte)')':
    /// - [ ] case >= (byte)'a' and <= (byte)'z':
    ///       case >= (byte)'A' and <= (byte)'Z':
    ///       case (byte)'_':
    /// - [ ] UTF-8 string literals (C# 11+): If you prefer avoiding casts altogether, a single-byte UTF-8 literal ("a"u8[0]) is technically a byte, though (byte)'a' is much more idiomatic and readable for lexer code.
    /// </summary>
    public SyntaxToken Lex()
    {
        ReadOnlySpan<byte> bytes = _doc.Bytes.AsSpan(0, _doc.Count);
        SyntaxKind[] singleCharKinds = s_singleCharTokenKinds;

        while (_pos < bytes.Length)
        {
            byte b = bytes[_pos];

            // 1. Fast O(1) lookup for all 24 single-character punctuation/operator tokens
            SyntaxKind singleKind = singleCharKinds[b];
            if (singleKind != SyntaxKind.None)
            {
                var startPosition = new Position(_indexLine, _indexChar);
                _pos++;
                _indexChar++;
                return new SyntaxToken(singleKind, startPosition, 1);
            }

            // 2. Multi-character token starters
            switch (b)
            {
                case >= (byte)'a' and <= (byte)'z':
                case >= (byte)'A' and <= (byte)'Z':
                case (byte)'_':
                    return Lex_IdentifierOrKeyword();

                case >= (byte)'0' and <= (byte)'9':
                    return Lex_Number();

                case (byte)' ':
                case (byte)'\t':
                case (byte)'\r':
                case (byte)'\n':
                    return Lex_Whitespace();

                case (byte)'/':
                    if (_pos + 1 < bytes.Length)
                    {
                        byte next = bytes[_pos + 1];
                        if (next == (byte)'/')
                            return Lex_SingleLineComment();
                        if (next == (byte)'*')
                            return Lex_MultiLineComment();
                    }
                    // Standalone '/' (division operator) — prevents infinite loop
                    var slashPos = new Position(_indexLine, _indexChar);
                    _pos++;
                    _indexChar++;
                    return new SyntaxToken(SyntaxKind.SlashToken, slashPos, 1); // Or your division SyntaxKind

                case (byte)'"':
                    return Lex_String('"');
                case (byte)'\'':
                    return Lex_String('\'');
                case (byte)'`':
                    return Lex_String('`');

                default:
                    // Unknown or multi-byte UTF-8 character
                    _pos++;
                    _indexChar++;
                    break;
            }
        }

        return new SyntaxToken(SyntaxKind.EndOfFileToken, new Position(_indexLine, _indexChar), 0);
    }

    /// <summary>
    /// TODO: Usage of reserved words with '@' prefix
    /// 
    /// Google AI (essentially 2 options):
    /// ==================================
    /// ...
    /// SIMD + Hash loop
    ///     (this is going to use SIMD to find the boundary of the identifier and then perform a more specialized loop that doesn't need bound checks to calculate the hash).
    ///     (but, this is slower for short identifiers. Think of a minified js file).
    /// ...
    /// 256-byte Lookup Table (fused scan + hash)
    /// ...
    /// </summary>
    public SyntaxToken Lex_IdentifierOrKeyword()
    {
        var startPosition = new Position(_indexLine, _indexChar);
        int tokenStartPos = _pos;
        int hash = 5381;

        ReadOnlySpan<byte> bytes = _doc.Bytes.AsSpan(0, _doc.Count);
        byte[] isIdentifierChar = s_isIdentifierChar;

        while (_pos < bytes.Length)
        {
            byte b = bytes[_pos];
            if (isIdentifierChar[b] != 0)
            {
                hash = ((hash << 5) + hash) + b;
                _pos++;
            }
            else
            {
                break;
            }
        }

        int length = _pos - tokenStartPos;
        _indexChar += length;

        ReadOnlySpan<byte> tokenSpan = bytes.Slice(tokenStartPos, length);

        var syntaxKind = SyntaxKind.IdentifierToken;
        var flagControlKeyword = false;

        switch (hash)
        {
            case 255671116: // const
                if (tokenSpan.SequenceEqual("const"u8))
                {
                    syntaxKind = SyntaxKind.ConstKeywordToken;
                    break;
                }
                break;
            case 193498058: // let
                if (tokenSpan.SequenceEqual("let"u8))
                {
                    syntaxKind = SyntaxKind.LetKeywordToken;
                    break;
                }
                break;
            case -735823797: // function
                if (tokenSpan.SequenceEqual("function"u8))
                {
                    syntaxKind = SyntaxKind.FunctionKeywordToken;
                    _functionDefinitionStartPositionList.Add(new FunctionDefinitionSyntax(startPosition));
                    break;
                }
                break;
            case 5863476: // if
                if (tokenSpan.SequenceEqual("if"u8))
                {
                    syntaxKind = SyntaxKind.IfKeywordToken;
                    flagControlKeyword = true;
                    break;
                }
                break;
            case 193507204: // try
                if (tokenSpan.SequenceEqual("try"u8))
                {
                    syntaxKind = SyntaxKind.TryKeywordToken;
                    break;
                }
                break;
            case 193491852: // for
                if (tokenSpan.SequenceEqual("for"u8))
                {
                    syntaxKind = SyntaxKind.ForKeywordToken;
                    flagControlKeyword = true;
                    break;
                }
                break;
            case 193508814: // var
                if (tokenSpan.SequenceEqual("var"u8))
                {
                    syntaxKind = SyntaxKind.VarKeywordToken;
                    break;
                }
                break;
            case 255173992: // catch
                if (tokenSpan.SequenceEqual("catch"u8))
                {
                    syntaxKind = SyntaxKind.CatchKeywordToken;
                    break;
                }
                break;
            case 422601765: // return
                if (tokenSpan.SequenceEqual("return"u8))
                {
                    syntaxKind = SyntaxKind.ReturnKeywordToken;
                    flagControlKeyword = true;
                    break;
                }
                break;
            case 482686839: // switch
                if (tokenSpan.SequenceEqual("switch"u8))
                {
                    syntaxKind = SyntaxKind.SwitchKeywordToken;
                    flagControlKeyword = true;
                    break;
                }
                break;
            case 2090140897: // case
                if (tokenSpan.SequenceEqual("case"u8))
                {
                    syntaxKind = SyntaxKind.CaseKeywordToken;
                    flagControlKeyword = true;
                    break;
                }
                break;
            case 253454819: // async
                if (tokenSpan.SequenceEqual("async"u8))
                {
                    syntaxKind = SyntaxKind.AsyncKeywordToken;
                    break;
                }
                break;
            case 2090224750: // else
                if (tokenSpan.SequenceEqual("else"u8))
                {
                    syntaxKind = SyntaxKind.ElseKeywordToken;
                    flagControlKeyword = true;
                    break;
                }
                break;
            case 142955658: // default
                if (tokenSpan.SequenceEqual("default"u8))
                {
                    syntaxKind = SyntaxKind.DefaultKeywordToken;
                    break;
                }
                break;
            case 275584441: // throw
                if (tokenSpan.SequenceEqual("throw"u8))
                {
                    syntaxKind = SyntaxKind.ThrowKeywordToken;
                    break;
                }
                break;
            case 193500239: // new
                if (tokenSpan.SequenceEqual("new"u8))
                {
                    syntaxKind = SyntaxKind.NewKeywordToken;
                    break;
                }
                break;
            case 253572283: // await
                if (tokenSpan.SequenceEqual("await"u8))
                {
                    syntaxKind = SyntaxKind.AwaitKeywordToken;
                    break;
                }
                break;
            case 255549147: // class
                if (tokenSpan.SequenceEqual("class"u8))
                {
                    syntaxKind = SyntaxKind.ClassKeywordToken;
                    break;
                }
                break;
            case 1638995115: // constructor
                if (tokenSpan.SequenceEqual("constructor"u8))
                {
                    syntaxKind = SyntaxKind.ConstructorKeywordToken;
                    break;
                }
                break;
            case 79720320: // import
                if (tokenSpan.SequenceEqual("import"u8))
                {
                    syntaxKind = SyntaxKind.ImportKeywordToken;
                    flagControlKeyword = true;
                    break;
                }
                break;
            case 2090267097: // from
                if (tokenSpan.SequenceEqual("from"u8))
                {
                    syntaxKind = SyntaxKind.FromKeywordToken;
                    flagControlKeyword = true;
                    break;
                }
                break;
            case -63776121: // export
                if (tokenSpan.SequenceEqual("export"u8))
                {
                    syntaxKind = SyntaxKind.ExportKeywordToken;
                    break;
                }
                break;
            case 2090759133: // this
                if (tokenSpan.SequenceEqual("this"u8))
                {
                    syntaxKind = SyntaxKind.ThisKeywordToken;
                    break;
                }
                break;
            case 279132286: // while
                if (tokenSpan.SequenceEqual("while"u8))
                {
                    syntaxKind = SyntaxKind.WhileKeywordToken;
                    flagControlKeyword = true;
                    break;
                }
                break;
            case 254582602: // break
                if (tokenSpan.SequenceEqual("break"u8))
                {
                    syntaxKind = SyntaxKind.BreakKeywordToken;
                    flagControlKeyword = true;
                    break;
                }
                break;
            case 1118763914: // continue
                if (tokenSpan.SequenceEqual("continue"u8))
                {
                    syntaxKind = SyntaxKind.ContinueKeywordToken;
                    flagControlKeyword = true;
                    break;
                }
                break;
            case 2090770405: // true
                if (tokenSpan.SequenceEqual("true"u8))
                {
                    syntaxKind = SyntaxKind.TrueKeywordToken;
                    break;
                }
                break;
            case 258723568: // false
                if (tokenSpan.SequenceEqual("false"u8))
                {
                    syntaxKind = SyntaxKind.FalseKeywordToken;
                    break;
                }
                break;
            case 2090557760: // null
                if (tokenSpan.SequenceEqual("null"u8))
                {
                    syntaxKind = SyntaxKind.NullKeywordToken;
                    break;
                }
                break;
            default:
                break;
        }

        if (_doc.Bytes[_pos] == '(')
        {
            if (_previousTokenSyntaxKind == SyntaxKind.NewKeywordToken)
            {
                SyntaxHighlightByteList.SetSyntaxHighlighting(_pos - length, length, TrackedSyntaxKind.Type);
            }
            else
            {
                SyntaxHighlightByteList.SetSyntaxHighlighting(_pos - length, length, TrackedSyntaxKind.Function);
            }
        }
        else if (_doc.Bytes[_pos] == ':')
        {
            SyntaxHighlightByteList.SetSyntaxHighlighting(_pos - length, length, TrackedSyntaxKind.Member);
        }
        else if (_previousTokenSyntaxKind == SyntaxKind.PeriodToken)
        {
            if (_previousPreviousTokenSyntaxKind == SyntaxKind.ThisKeywordToken)
            {
                SyntaxHighlightByteList.SetSyntaxHighlighting(_pos - length, length, TrackedSyntaxKind.Identifier);
            }
            else
            {
                SyntaxHighlightByteList.SetSyntaxHighlighting(_pos - length, length, TrackedSyntaxKind.Member);
            }
        }
        else
        {
            if (syntaxKind == SyntaxKind.IdentifierToken)
            {
                SyntaxHighlightByteList.SetSyntaxHighlighting(_pos - length, length, TrackedSyntaxKind.Identifier);
            }
            else if (flagControlKeyword)
            {
                SyntaxHighlightByteList.SetSyntaxHighlighting(_pos - length, length, TrackedSyntaxKind.KeywordControl);
            }
            else
            {
                SyntaxHighlightByteList.SetSyntaxHighlighting(_pos - length, length, TrackedSyntaxKind.Keyword);
            }
        }

        if (_peekTokenExists)
        {
            _peekIdentifierHash = hash;
        }
        else
        {
            _identifierHash = hash;
        }
        return new SyntaxToken(syntaxKind, startPosition, length);
    }

    /// <summary>
    /// TODO: alternative syntaxes for typing numbers; supports '123' and '123.456'
    /// 
    /// Google AI:
    /// ==========
    /// 2. Two Ways to Optimize Lex_Number()
    /// Option A: Tighter Scalar Loop (Fastest for typical JS code)
    /// ...
    /// Option B: SIMD Version with SearchValues<byte>
    /// </summary>
    public SyntaxToken Lex_Number()
    {
        var startPosition = new Position(_indexLine, _indexChar);
        int tokenStartPos = _pos;
        _pos++;

        ReadOnlySpan<byte> bytes = _doc.Bytes.AsSpan(0, _doc.Count);

        while (_pos < bytes.Length)
        {
            byte b = bytes[_pos];
            // Unsigned subtraction trick checks '0'..'9' in a single comparison
            if ((uint)(b - '0') <= 9 || b == (byte)'.')
            {
                _pos++;
            }
            else
            {
                break;
            }
        }

        int length = _pos - tokenStartPos;
        _indexChar += length;
        return new SyntaxToken(SyntaxKind.NumberToken, startPosition, length);
    }


    public SyntaxToken Lex_Whitespace()
    {
        var startPosition = new Position(_indexLine, _indexChar);
        int tokenStartPos = _pos;

        ReadOnlySpan<byte> remaining = _doc.Bytes.AsSpan(_pos, _doc.Count - _pos);

        // SIMD scan: jumps 32 bytes at a time to the first non-whitespace byte
        int wsLength = remaining.IndexOfAnyExcept(s_whitespaceSearch);
        if (wsLength == -1)
        {
            wsLength = remaining.Length;
        }

        ReadOnlySpan<byte> wsSpan = remaining.Slice(0, wsLength);

        // Fast path: check if this whitespace run contains any line breaks
        int firstNewline = wsSpan.IndexOfAny((byte)'\n', (byte)'\r');
        if (firstNewline == -1)
        {
            // Horizontal whitespace only (spaces/tabs): zero loop needed
            _pos += wsLength;
            _indexChar += wsLength;
            return new SyntaxToken(SyntaxKind.WhitespaceToken, startPosition, wsLength);
        }

        // Multiline path: jump straight to the first newline, then count lines/columns
        int i = firstNewline;
        _indexChar = 0;

        while (i < wsSpan.Length)
        {
            byte b = wsSpan[i];
            if (b == (byte)'\n')
            {
                _indexLine++;
                _indexChar = 0;
                i++;
            }
            else if (b == (byte)'\r')
            {
                _indexLine++;
                _indexChar = 0;
                i++;
                if (i < wsSpan.Length && wsSpan[i] == (byte)'\n')
                {
                    i++;
                }
            }
            else
            {
                // Spaces or tabs after a newline (e.g., indentation on the new line)
                _indexChar++;
                i++;
            }
        }

        _pos += wsLength;
        int length = _pos - tokenStartPos;
        return new SyntaxToken(SyntaxKind.WhitespaceToken, startPosition, length);
    }

    public SyntaxToken Lex_String(char terminator)
    {
        _seenLineEnd_flagForStringsAndComments = false;

        var startPosition = new Position(_indexLine, _indexChar);
        int tokenStartPos = _pos;

        // Skip opening quote
        _pos++;
        _indexChar++;

        byte terminatorByte = (byte)terminator;
        SearchValues<byte> searchValues = terminator switch
        {
            '\'' => s_singleQuoteSearch,
            '"' => s_doubleQuoteSearch,
            _ => s_backtickSearch
        };

        ReadOnlySpan<byte> bytes = _doc.Bytes.AsSpan(0, _doc.Count);

        while (_pos < bytes.Length)
        {
            // SIMD scan: jumps 32 bytes at a time to the next quote, '\', '\n', or '\r'
            int offset = bytes.Slice(_pos).IndexOfAny(searchValues);

            // Unterminated string (reached EOF)
            if (offset == -1)
            {
                int remaining = bytes.Length - _pos;
                _pos = bytes.Length;
                _indexChar += remaining;
                break;
            }

            // Advance past all regular characters before the matched byte
            _pos += offset;
            _indexChar += offset;

            byte matched = bytes[_pos];
            if (matched == terminatorByte)
            {
                _pos++;
                _indexChar++;
                break;
            }
            else if (matched == (byte)'\\')
            {
                // Skip backslash and escaped character
                _pos++;
                _indexChar++;
                if (_pos < bytes.Length)
                {
                    // Keep line/char tracking accurate if an escaped newline (line continuation) occurs
                    if (bytes[_pos] == (byte)'\n')
                    {
                        _seenLineEnd_flagForStringsAndComments = true;
                        _pos++;
                        _indexLine++;
                        _indexChar = 0;
                    }
                    else if (bytes[_pos] == (byte)'\r')
                    {
                        _seenLineEnd_flagForStringsAndComments = true;
                        _pos++;
                        if (_pos < bytes.Length && bytes[_pos] == (byte)'\n')
                        {
                            _pos++;
                        }
                        _indexLine++;
                        _indexChar = 0;
                    }
                    else
                    {
                        _pos++;
                        _indexChar++;
                    }
                }
            }
            else if (matched == (byte)'\n')
            {
                _pos++;
                _indexLine++;
                _indexChar = 0;
                if (terminator == '`')
                {
                    _seenLineEnd_flagForStringsAndComments = true;
                }
                else
                {
                    break;
                }
            }
            else // matched == (byte)'\r'
            {
                _pos++;
                if (_pos < bytes.Length && bytes[_pos] == (byte)'\n')
                {
                    _pos++;
                }
                _indexLine++;
                _indexChar = 0;
                if (terminator == '`')
                {
                    _seenLineEnd_flagForStringsAndComments = true;
                }
                else
                {
                    break;
                }
            }
        }

        int length = _pos - tokenStartPos;
        SyntaxHighlightByteList.SetSyntaxHighlighting(tokenStartPos, length, TrackedSyntaxKind.String);
        return new SyntaxToken(SyntaxKind.StringToken, startPosition, length, tokenStartPos);
    }


    public SyntaxToken Lex_SingleLineComment()
    {
        var startPosition = new Position(_indexLine, _indexChar);
        int tokenStartPos = _pos;

        // Skip opening "//"
        _pos += 2;
        _indexChar += 2;

        ReadOnlySpan<byte> remaining = _doc.Bytes.AsSpan(_pos, _doc.Count - _pos);

        // Single SIMD scan: jumps 32 bytes at a time straight to the next '\n' or '\r'
        int offset = remaining.IndexOfAny((byte)'\n', (byte)'\r');

        if (offset == -1)
        {
            // Single-line comment reaches EOF with no trailing newline
            _pos = _doc.Count;
            _indexChar += remaining.Length;
        }
        else
        {
            _pos += offset;

            if (_doc.Bytes[_pos] == (byte)'\r')
            {
                _pos++;
                if (_pos < _doc.Count && _doc.Bytes[_pos] == (byte)'\n')
                {
                    _pos++;
                }
            }
            else // '\n'
            {
                _pos++;
            }

            _indexLine++;
            _indexChar = 0;
        }

        int length = _pos - tokenStartPos;
        SyntaxHighlightByteList.SetSyntaxHighlighting(tokenStartPos, length, TrackedSyntaxKind.Comment);
        return new SyntaxToken(SyntaxKind.SingleLineCommentToken, startPosition, length);
    }

    /// <summary>
    /// I'm going to have everything length wise as though '\r\n' are just '\n'.
    /// </summary>
    public SyntaxToken Lex_MultiLineComment()
    {
        _seenLineEnd_flagForStringsAndComments = false;

        var startPosition = new Position(_indexLine, _indexChar);
        int tokenStartPos = _pos;

        // Skip opening "/*"
        _pos += 2;
        _indexChar += 2;

        ReadOnlySpan<byte> bytes = _doc.Bytes.AsSpan(0, _doc.Count);

        while (_pos < bytes.Length)
        {
            // SIMD scan: jumps 32 bytes at a time to the next '*', '\n', or '\r'
            int offset = bytes.Slice(_pos).IndexOfAny((byte)'*', (byte)'\n', (byte)'\r');

            // Unterminated multi-line comment (reached EOF)
            if (offset == -1)
            {
                int remaining = bytes.Length - _pos;
                _pos = bytes.Length;
                _indexChar += remaining;
                break;
            }

            // Advance past all regular characters before the matched byte
            _pos += offset;
            _indexChar += offset;

            byte matched = bytes[_pos];
            if (matched == (byte)'*')
            {
                _pos++;
                _indexChar++;
                if (_pos < bytes.Length && bytes[_pos] == (byte)'/')
                {
                    _pos++;
                    _indexChar++;
                    break;
                }
            }
            else if (matched == (byte)'\n')
            {
                _seenLineEnd_flagForStringsAndComments = true;
                _pos++;
                _indexLine++;
                _indexChar = 0;
            }
            else // matched == (byte)'\r'
            {
                _seenLineEnd_flagForStringsAndComments = true;
                _pos++;
                if (_pos < bytes.Length && bytes[_pos] == (byte)'\n')
                {
                    _pos++;
                }
                _indexLine++;
                _indexChar = 0;
            }
        }

        int length = _pos - tokenStartPos;
        SyntaxHighlightByteList.SetSyntaxHighlighting(tokenStartPos, length, TrackedSyntaxKind.Comment);
        return new SyntaxToken(SyntaxKind.MultiLineCommentToken, startPosition, length, tokenStartPos);
    }
}

/*
 * - [ ] Maybe will do what I call, but don't actually know the name of,  "implicit global variable declaration" where you leave off the 'let', 'const', or 'var' for an undefined variable that you assign.
*/

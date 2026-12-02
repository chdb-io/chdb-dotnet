namespace ChDb;

/// <summary>
/// How a scalar function registered with <see cref="ChDb.RegisterScalarFunction{T, TResult}(string, Func{T, TResult}, ScalarFunctionOptions?)"/>
/// is declared to chDB. Every property is optional.
/// </summary>
public record ScalarFunctionOptions
{
    /// <summary>
    /// The ClickHouse types of the arguments, one per parameter, e.g. <c>"Int64"</c> or <c>"DateTime64(3, 'UTC')"</c>.
    /// By default each parameter's CLR type maps to one: <c>long</c> to <c>Int64</c>, <c>string</c> to <c>String</c>, ...
    /// An argument of another type is accepted when it converts to the declared one without loss, e.g. an
    /// <c>Int32</c> for an <c>Int64</c>, and reaches the function converted.
    /// </summary>
    public IReadOnlyList<string>? ArgumentTypes { get; set; }

    /// <summary>
    /// The ClickHouse type of the result, e.g. <c>"Nullable(String)"</c>. By default the CLR result type maps to
    /// one, a nullable value type to a <c>Nullable(...)</c> one. chDB converts what the function returns to it,
    /// and fails the query on a value that does not fit, such as a NULL for a type that is not <c>Nullable</c>.
    /// </summary>
    public string? ReturnType { get; set; }

    /// <summary>
    /// Whether the function is pure: it returns the same result for the same arguments, so chDB may evaluate a call
    /// with constant arguments once. Set it to <c>false</c> for one like <c>rand()</c>, which chDB then evaluates for
    /// every row. By default a function with parameters is pure and one without parameters is not, as in DuckDB.NET.
    /// </summary>
    public bool? IsPureFunction { get; set; }

    /// <summary>
    /// Whether the function handles NULL arguments itself: they reach it as <c>null</c>. Otherwise a row with a NULL
    /// argument yields NULL without calling the function, and the result becomes <c>Nullable</c> when an argument can
    /// be NULL. By default a function with a parameter of a nullable value type, such as <c>int?</c>, handles NULLs.
    /// </summary>
    public bool? HandlesNulls { get; set; }

    /// <summary>
    /// Whether <c>String</c> arguments arrive as bytes, without the check that they hold valid UTF-8 that
    /// chDB makes otherwise. By default they do for a function with a <c>byte[]</c> parameter.
    /// </summary>
    public bool? BinaryStrings { get; set; }
}

/// <summary>
/// Reads one argument of a scalar function, for every row of the batch the function is called with.
/// It is valid during that call only.
/// </summary>
public interface IScalarFunctionReader
{
    /// <summary>
    /// The CLR type that <see cref="GetValue(int)"/> returns for this argument: <c>long</c> for an <c>Int64</c>,
    /// <c>string</c> for a <c>String</c>, <c>byte[]</c> for a binary string, ...
    /// </summary>
    Type ClrType { get; }

    /// <summary>
    /// Whether the argument has a value in the row, as opposed to NULL.
    /// </summary>
    bool IsValid(int row);

    /// <summary>
    /// The value of the argument in the row, as <typeparamref name="T"/>: <c>null</c> for a NULL when
    /// <typeparamref name="T"/> can hold one.
    /// </summary>
    T GetValue<T>(int row);

    /// <summary>
    /// The value of the argument in the row, as its <see cref="ClrType"/>, or <c>null</c> for a NULL.
    /// </summary>
    object? GetValue(int row);
}

/// <summary>
/// Writes the result of a scalar function, for every row of the batch the function is called with.
/// A row that is not written is NULL. It is valid during that call only.
/// </summary>
public interface IScalarFunctionWriter
{
    /// <summary>
    /// Makes the result of the row NULL.
    /// </summary>
    void WriteNull(int row);

    /// <summary>
    /// Writes the result of the row; <c>null</c> writes a NULL.
    /// </summary>
    void WriteValue<T>(T value, int row);
}

public static partial class ChDb
{
    /// <summary>
    /// Registers a function without parameters, callable from SQL by <paramref name="name"/>.
    /// See <see cref="RegisterScalarFunction{T, TResult}(string, Func{T, TResult}, ScalarFunctionOptions?)"/>.
    /// </summary>
    public static void RegisterScalarFunction<TResult>(string name, Func<TResult> function, ScalarFunctionOptions? options = null)
    {
        if (function is null)
            throw new ArgumentNullException(nameof(function));
        ScalarFunctions.Register<TResult>(name, options, [], (_, result, rows) =>
        {
            for (var row = 0; row < rows; row++)
                result.Write(row, function());
        });
    }

    /// <summary>
    /// Registers a function of one parameter, callable from SQL by <paramref name="name"/> in every session and
    /// stateless query of the process until <see cref="DropScalarFunction"/> drops it.
    /// </summary>
    /// <param name="name">The SQL name, which no built-in or other user-defined function may have.</param>
    /// <param name="function">The function, which chDB calls from several threads at once, and which must not
    /// call into chDB. An exception it throws fails the query with its message.</param>
    /// <param name="options">ClickHouse types and flags, if not the defaults.</param>
    /// <exception cref="ArgumentException">The name is empty, or the function takes or returns a type that has no
    /// ClickHouse type.</exception>
    /// <exception cref="InvalidOperationException">chDB refused the function, e.g. for its name or a type.</exception>
    /// <exception cref="NotSupportedException">The loaded libchdb predates scalar functions.</exception>
    /// <remarks>
    /// Unlike in DuckDB.NET, a function is registered for the process, not for a connection: it stays registered
    /// when sessions are disposed and when the engine restarts on another data path.
    /// </remarks>
    public static void RegisterScalarFunction<T, TResult>(string name, Func<T, TResult> function, ScalarFunctionOptions? options = null)
    {
        if (function is null)
            throw new ArgumentNullException(nameof(function));
        ScalarFunctions.Register<TResult>(name, options, [typeof(T)], (arguments, result, rows) =>
        {
            var argument = arguments[0];
            for (var row = 0; row < rows; row++)
                result.Write(row, function(argument.Read<T>(row)));
        });
    }

    /// <summary>
    /// Registers a function of two parameters, callable from SQL by <paramref name="name"/>.
    /// See <see cref="RegisterScalarFunction{T, TResult}(string, Func{T, TResult}, ScalarFunctionOptions?)"/>.
    /// </summary>
    public static void RegisterScalarFunction<T1, T2, TResult>(string name, Func<T1, T2, TResult> function, ScalarFunctionOptions? options = null)
    {
        if (function is null)
            throw new ArgumentNullException(nameof(function));
        ScalarFunctions.Register<TResult>(name, options, [typeof(T1), typeof(T2)], (arguments, result, rows) =>
        {
            var (argument1, argument2) = (arguments[0], arguments[1]);
            for (var row = 0; row < rows; row++)
                result.Write(row, function(argument1.Read<T1>(row), argument2.Read<T2>(row)));
        });
    }

    /// <summary>
    /// Registers a function of three parameters, callable from SQL by <paramref name="name"/>.
    /// See <see cref="RegisterScalarFunction{T, TResult}(string, Func{T, TResult}, ScalarFunctionOptions?)"/>.
    /// </summary>
    public static void RegisterScalarFunction<T1, T2, T3, TResult>(string name, Func<T1, T2, T3, TResult> function, ScalarFunctionOptions? options = null)
    {
        if (function is null)
            throw new ArgumentNullException(nameof(function));
        ScalarFunctions.Register<TResult>(name, options, [typeof(T1), typeof(T2), typeof(T3)], (arguments, result, rows) =>
        {
            var (argument1, argument2, argument3) = (arguments[0], arguments[1], arguments[2]);
            for (var row = 0; row < rows; row++)
                result.Write(row, function(argument1.Read<T1>(row), argument2.Read<T2>(row), argument3.Read<T3>(row)));
        });
    }

    /// <summary>
    /// Registers a function of four parameters, callable from SQL by <paramref name="name"/>.
    /// See <see cref="RegisterScalarFunction{T, TResult}(string, Func{T, TResult}, ScalarFunctionOptions?)"/>.
    /// </summary>
    public static void RegisterScalarFunction<T1, T2, T3, T4, TResult>(string name, Func<T1, T2, T3, T4, TResult> function, ScalarFunctionOptions? options = null)
    {
        if (function is null)
            throw new ArgumentNullException(nameof(function));
        ScalarFunctions.Register<TResult>(name, options, [typeof(T1), typeof(T2), typeof(T3), typeof(T4)], (arguments, result, rows) =>
        {
            var (argument1, argument2, argument3, argument4) = (arguments[0], arguments[1], arguments[2], arguments[3]);
            for (var row = 0; row < rows; row++)
                result.Write(row, function(argument1.Read<T1>(row), argument2.Read<T2>(row), argument3.Read<T3>(row), argument4.Read<T4>(row)));
        });
    }

    /// <summary>
    /// Registers a function without parameters that computes a whole batch of rows at a time: it gets a writer
    /// for the results and the number of rows. See <see cref="RegisterScalarFunction{T, TResult}(string, Func{T, TResult}, ScalarFunctionOptions?)"/>.
    /// </summary>
    public static void RegisterScalarFunction<TResult>(string name, Action<IScalarFunctionWriter, int> function, ScalarFunctionOptions? options = null)
    {
        if (function is null)
            throw new ArgumentNullException(nameof(function));
        ScalarFunctions.Register<TResult>(name, options, [], (_, result, rows) => function(result, rows));
    }

    /// <summary>
    /// Registers a function of one parameter that computes a whole batch of rows at a time: it gets a reader per
    /// argument, a writer for the results and the number of rows. The type parameters give the default
    /// ClickHouse types. See <see cref="RegisterScalarFunction{T, TResult}(string, Func{T, TResult}, ScalarFunctionOptions?)"/>.
    /// </summary>
    public static void RegisterScalarFunction<T, TResult>(string name, Action<IReadOnlyList<IScalarFunctionReader>, IScalarFunctionWriter, int> function, ScalarFunctionOptions? options = null)
    {
        if (function is null)
            throw new ArgumentNullException(nameof(function));
        ScalarFunctions.Register<TResult>(name, options, [typeof(T)], (arguments, result, rows) => function(arguments, result, rows));
    }

    /// <summary>
    /// Registers a function of two parameters that computes a whole batch of rows at a time.
    /// See <see cref="RegisterScalarFunction{T, TResult}(string, Action{IReadOnlyList{IScalarFunctionReader}, IScalarFunctionWriter, int}, ScalarFunctionOptions?)"/>.
    /// </summary>
    public static void RegisterScalarFunction<T1, T2, TResult>(string name, Action<IReadOnlyList<IScalarFunctionReader>, IScalarFunctionWriter, int> function, ScalarFunctionOptions? options = null)
    {
        if (function is null)
            throw new ArgumentNullException(nameof(function));
        ScalarFunctions.Register<TResult>(name, options, [typeof(T1), typeof(T2)], (arguments, result, rows) => function(arguments, result, rows));
    }

    /// <summary>
    /// Registers a function of three parameters that computes a whole batch of rows at a time.
    /// See <see cref="RegisterScalarFunction{T, TResult}(string, Action{IReadOnlyList{IScalarFunctionReader}, IScalarFunctionWriter, int}, ScalarFunctionOptions?)"/>.
    /// </summary>
    public static void RegisterScalarFunction<T1, T2, T3, TResult>(string name, Action<IReadOnlyList<IScalarFunctionReader>, IScalarFunctionWriter, int> function, ScalarFunctionOptions? options = null)
    {
        if (function is null)
            throw new ArgumentNullException(nameof(function));
        ScalarFunctions.Register<TResult>(name, options, [typeof(T1), typeof(T2), typeof(T3)], (arguments, result, rows) => function(arguments, result, rows));
    }

    /// <summary>
    /// Registers a function of four parameters that computes a whole batch of rows at a time.
    /// See <see cref="RegisterScalarFunction{T, TResult}(string, Action{IReadOnlyList{IScalarFunctionReader}, IScalarFunctionWriter, int}, ScalarFunctionOptions?)"/>.
    /// </summary>
    public static void RegisterScalarFunction<T1, T2, T3, T4, TResult>(string name, Action<IReadOnlyList<IScalarFunctionReader>, IScalarFunctionWriter, int> function, ScalarFunctionOptions? options = null)
    {
        if (function is null)
            throw new ArgumentNullException(nameof(function));
        ScalarFunctions.Register<TResult>(name, options, [typeof(T1), typeof(T2), typeof(T3), typeof(T4)], (arguments, result, rows) => function(arguments, result, rows));
    }

    /// <summary>
    /// Drops a function registered with <c>RegisterScalarFunction</c>. A query that already uses it finishes
    /// with it; the function is released once no query uses it anymore.
    /// </summary>
    /// <exception cref="InvalidOperationException">No function of that name is registered.</exception>
    /// <exception cref="NotSupportedException">The loaded libchdb predates scalar functions.</exception>
    public static void DropScalarFunction(string name) => ScalarFunctions.Drop(name);
}

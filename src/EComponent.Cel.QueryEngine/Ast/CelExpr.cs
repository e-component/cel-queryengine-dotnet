namespace EComponent.Cel.QueryEngine.Ast;

public abstract record CelExpr;

public sealed record LiteralExpr(object? Value) : CelExpr;

public sealed record IdentExpr(string Name) : CelExpr;

public sealed record SelectExpr(CelExpr Operand, string Field) : CelExpr;

public sealed record IndexExpr(CelExpr Operand, CelExpr Index) : CelExpr;

public sealed record ListExpr(IReadOnlyList<CelExpr> Elements) : CelExpr;

public sealed record MapExpr(IReadOnlyList<(CelExpr Key, CelExpr Value)> Entries) : CelExpr;

public sealed record UnaryExpr(string Operator, CelExpr Operand) : CelExpr;

public sealed record BinaryExpr(string Operator, CelExpr Left, CelExpr Right) : CelExpr;

public sealed record ConditionalExpr(CelExpr Condition, CelExpr TrueBranch, CelExpr FalseBranch) : CelExpr;

public sealed record CallExpr(CelExpr? Target, string Function, IReadOnlyList<CelExpr> Args) : CelExpr;

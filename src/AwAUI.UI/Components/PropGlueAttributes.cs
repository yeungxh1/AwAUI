using System;

namespace AwAUI.UI;

/// <summary>
/// 标记在 <see cref="Component"/> 派生类上，指示源生成器生成始终返回 <c>false</c> 的 <c>PropsEqual</c>，
/// 使组件在每次父级重建时都会重建（同时仍自动生成 <c>AdoptProps</c> 与 <c>CanAdoptProps</c>）。
/// 适用于接收可变 ViewModel 引用且无需手写 <c>PropsEqual</c>/<c>AdoptProps</c> 的组件。
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = true, AllowMultiple = false)]
public sealed class AlwaysRebuildAttribute : Attribute
{
}

/// <summary>
/// 标记在 <see cref="Component"/> 的 Prop 属性上，指示源生成器在自动生成的 <c>PropsEqual</c>
/// （以及 <c>init</c> 属性的 <c>CanAdoptProps</c>）中忽略该属性，避免其单独触发重建；
/// 非 <c>init</c> 属性在组件重建时仍会由 <c>AdoptProps</c> 同步到存活实例。
/// </summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false, AllowMultiple = false)]
public sealed class PropIgnoreAttribute : Attribute
{
}

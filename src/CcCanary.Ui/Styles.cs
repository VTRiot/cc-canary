using System.Globalization;

namespace CcCanary.Ui;

// The control templates. A template has no code-only form in WPF, so this one part is XAML text.
internal static class Styles
{
    private static string N(double v) => v.ToString(CultureInfo.InvariantCulture);

    public static readonly string Xaml = """
<ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
  <Style x:Key="Cc.FocusRing">
    <Setter Property="Control.Template">
      <Setter.Value>
        <ControlTemplate>
          <Rectangle Margin="-5" RadiusX="{CardRadius}" RadiusY="{CardRadius}" Stroke="#F5EFE4" StrokeThickness="3"/>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <Style x:Key="Cc.Button.Secondary" TargetType="Button">
    <Setter Property="Foreground" Value="{DynamicResource Cc.Text}"/>
    <Setter Property="Background" Value="{DynamicResource Cc.Button}"/>
    <Setter Property="BorderBrush" Value="{DynamicResource Cc.ButtonLine}"/>
    <Setter Property="BorderThickness" Value="{Line}"/>
    <Setter Property="FontSize" Value="{ButtonText}"/>
    <Setter Property="FontWeight" Value="SemiBold"/>
    <Setter Property="Height" Value="{ButtonHeight}"/>
    <Setter Property="Padding" Value="44,0"/>
    <Setter Property="Cursor" Value="Hand"/>
    <Setter Property="FocusVisualStyle" Value="{StaticResource Cc.FocusRing}"/>
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="Button">
          <Grid x:Name="all">
            <Border Background="{TemplateBinding Background}" BorderBrush="{TemplateBinding BorderBrush}" BorderThickness="{TemplateBinding BorderThickness}" CornerRadius="{CardRadius}"/>
            <Border x:Name="light" Background="White" Opacity="0" CornerRadius="{CardRadius}"/>
            <ContentPresenter Margin="{TemplateBinding Padding}" HorizontalAlignment="Center" VerticalAlignment="Center" RecognizesAccessKey="True"/>
          </Grid>
          <ControlTemplate.Triggers>
            <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="light" Property="Opacity" Value="0.08"/></Trigger>
            <Trigger Property="IsPressed" Value="True"><Setter TargetName="light" Property="Opacity" Value="0.16"/></Trigger>
            <Trigger Property="IsEnabled" Value="False"><Setter TargetName="all" Property="Opacity" Value="0.4"/></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <Style x:Key="Cc.Button.Primary" TargetType="Button" BasedOn="{StaticResource Cc.Button.Secondary}">
    <Setter Property="Foreground" Value="White"/>
    <Setter Property="Background" Value="{DynamicResource Cc.Primary}"/>
    <Setter Property="BorderBrush" Value="{DynamicResource Cc.Accent}"/>
  </Style>

  <!-- 1.4.1: the two answers to a detection: red = end what was frozen, cyan = let it go on -->
  <Style x:Key="Cc.Button.End" TargetType="Button" BasedOn="{StaticResource Cc.Button.Secondary}">
    <Setter Property="Foreground" Value="White"/>
    <Setter Property="Background" Value="#D32F3A"/>
    <Setter Property="BorderBrush" Value="#FF8A8A"/>
  </Style>
  <Style x:Key="Cc.Button.LetGo" TargetType="Button" BasedOn="{StaticResource Cc.Button.Secondary}">
    <Setter Property="Foreground" Value="#06262C"/>
    <Setter Property="Background" Value="#2FC4DB"/>
    <Setter Property="BorderBrush" Value="#A5EEF8"/>
  </Style>

  <Style x:Key="Cc.Button.Flat" TargetType="Button">
    <Setter Property="Foreground" Value="{DynamicResource Cc.Text}"/>
    <Setter Property="Background" Value="Transparent"/>
    <Setter Property="FocusVisualStyle" Value="{StaticResource Cc.FocusRing}"/>
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="Button">
          <Grid x:Name="all">
            <Border Background="{TemplateBinding Background}" CornerRadius="{FieldRadius}"/>
            <Border x:Name="light" Background="White" Opacity="0" CornerRadius="{FieldRadius}"/>
            <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center"/>
          </Grid>
          <ControlTemplate.Triggers>
            <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="light" Property="Opacity" Value="0.1"/></Trigger>
            <Trigger Property="IsEnabled" Value="False"><Setter TargetName="all" Property="Opacity" Value="0.4"/></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <Style x:Key="Cc.TextBox" TargetType="TextBox">
    <Setter Property="Foreground" Value="{DynamicResource Cc.Text}"/>
    <Setter Property="CaretBrush" Value="{DynamicResource Cc.Text}"/>
    <Setter Property="Background" Value="{DynamicResource Cc.Field}"/>
    <Setter Property="BorderBrush" Value="{DynamicResource Cc.FieldLine}"/>
    <Setter Property="Height" Value="{FieldHeight}"/>
    <Setter Property="FontSize" Value="{Text}"/>
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="TextBox">
          <Border x:Name="box" Background="{TemplateBinding Background}" BorderBrush="{TemplateBinding BorderBrush}" BorderThickness="{Line}" CornerRadius="{FieldRadius}">
            <ScrollViewer x:Name="PART_ContentHost" Margin="16,0" VerticalAlignment="Center"/>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property="IsKeyboardFocused" Value="True"><Setter TargetName="box" Property="BorderBrush" Value="{DynamicResource Cc.Accent}"/></Trigger>
            <Trigger Property="IsEnabled" Value="False"><Setter TargetName="box" Property="Opacity" Value="0.4"/></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <Style x:Key="Cc.PasswordBox" TargetType="PasswordBox">
    <Setter Property="Foreground" Value="{DynamicResource Cc.Text}"/>
    <Setter Property="CaretBrush" Value="{DynamicResource Cc.Text}"/>
    <Setter Property="Background" Value="{DynamicResource Cc.Field}"/>
    <Setter Property="BorderBrush" Value="{DynamicResource Cc.FieldLine}"/>
    <Setter Property="Height" Value="{FieldHeight}"/>
    <Setter Property="FontSize" Value="{Text}"/>
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="PasswordBox">
          <Border x:Name="box" Background="{TemplateBinding Background}" BorderBrush="{TemplateBinding BorderBrush}" BorderThickness="{Line}" CornerRadius="{FieldRadius}">
            <ScrollViewer x:Name="PART_ContentHost" Margin="16,0" VerticalAlignment="Center"/>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property="IsKeyboardFocused" Value="True"><Setter TargetName="box" Property="BorderBrush" Value="{DynamicResource Cc.Accent}"/></Trigger>
            <Trigger Property="IsEnabled" Value="False"><Setter TargetName="box" Property="Opacity" Value="0.4"/></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <Style x:Key="Cc.CheckBox" TargetType="CheckBox">
    <Setter Property="Foreground" Value="{DynamicResource Cc.Text}"/>
    <Setter Property="Cursor" Value="Hand"/>
    <Setter Property="FocusVisualStyle" Value="{StaticResource Cc.FocusRing}"/>
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="CheckBox">
          <StackPanel x:Name="all" Orientation="Horizontal" Background="Transparent">
            <Grid Width="{CheckSize}" Height="{CheckSize}" VerticalAlignment="Center">
              <Border x:Name="box" BorderBrush="{DynamicResource Cc.Text}" BorderThickness="2.5" CornerRadius="6"/>
              <Path x:Name="tick" Data="M6,16 L12,22 L24,9" Stroke="White" StrokeThickness="3.5" Visibility="Collapsed"/>
            </Grid>
            <ContentPresenter Margin="20,0,0,0" VerticalAlignment="Center"/>
          </StackPanel>
          <ControlTemplate.Triggers>
            <Trigger Property="IsChecked" Value="True">
              <Setter TargetName="box" Property="Background" Value="{DynamicResource Cc.Accent}"/>
              <Setter TargetName="box" Property="BorderBrush" Value="{DynamicResource Cc.Accent}"/>
              <Setter TargetName="tick" Property="Visibility" Value="Visible"/>
            </Trigger>
            <Trigger Property="IsEnabled" Value="False"><Setter TargetName="all" Property="Opacity" Value="0.4"/></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <Style x:Key="Cc.Thumb" TargetType="Thumb">
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="Thumb"><Border Margin="2,0" CornerRadius="5" Background="#8E8B86"/></ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
  <Style TargetType="ScrollBar">
    <Setter Property="Width" Value="14"/>
    <Setter Property="MinWidth" Value="14"/>
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="ScrollBar">
          <Track x:Name="PART_Track" IsDirectionReversed="True">
            <Track.Thumb><Thumb Style="{StaticResource Cc.Thumb}"/></Track.Thumb>
          </Track>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
</ResourceDictionary>
"""
        .Replace("{CardRadius}", N(Metrics.CardRadius))
        .Replace("{FieldRadius}", N(Metrics.FieldRadius))
        .Replace("{Line}", N(Metrics.Line))
        .Replace("{ButtonText}", N(Metrics.ButtonText))
        .Replace("{ButtonHeight}", N(Metrics.ButtonHeight))
        .Replace("{FieldHeight}", N(Metrics.FieldHeight))
        .Replace("{Text}\"", N(Metrics.Text) + "\"")
        .Replace("{CheckSize}", N(Metrics.CheckSize));
}

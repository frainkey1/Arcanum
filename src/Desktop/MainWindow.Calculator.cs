using System.Windows;

namespace Arcanum.Desktop;

public partial class MainWindow
{
    private CalculatorWindow? calculator;

    private void OpenCalculator_Click(object sender, RoutedEventArgs e)
    {
        if (calculator is { } open)
        {
            open.Activate();
            return;
        }

        calculator = new CalculatorWindow { Owner = this };
        calculator.Closed += (_, _) => calculator = null;
        calculator.Show();
    }
}

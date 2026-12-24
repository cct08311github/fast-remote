# Runs inside the remote session of the made-up test user. It covers the screen with a window of one color with a text box,
# and writes down what arrives there, so that the experiment can see it from outside.
Add-Type -AssemblyName System.Windows.Forms, System.Drawing
Add-Type -Namespace Check -Name Dpi -MemberDefinition '[DllImport("user32.dll")] public static extern bool SetProcessDPIAware();'
$null = [Check.Dpi]::SetProcessDPIAware()
$public = $env:PUBLIC
$form = New-Object Windows.Forms.Form
$form.FormBorderStyle = 'None'
$form.WindowState = 'Maximized'
$form.TopMost = $true
$form.BackColor = [Drawing.Color]::FromArgb(0, 160, 96)
$box = New-Object Windows.Forms.TextBox
$box.Location = New-Object Drawing.Point(20, 20)
$box.Width = 400
$form.Controls.Add($box)
$box.Add_MouseDown({ $box.Clear() })
$form.Add_MouseDown({ param($from, $at) "$($at.X) $($at.Y) $([DateTime]::UtcNow.Ticks)" | Set-Content "$public\sandbox-remote-click.txt" })
$box.Add_TextChanged({ $box.Text | Set-Content "$public\sandbox-remote-text.txt" })
$script:applied = ''
$timer = New-Object Windows.Forms.Timer
$timer.Interval = 500
$timer.Add_Tick({
    try {
        $want = Get-Content "$public\sandbox-set-clip.txt" -Raw -ErrorAction SilentlyContinue
        if ($want -and $want.Trim() -ne $script:applied) { [Windows.Forms.Clipboard]::SetText($want.Trim()); $script:applied = $want.Trim() }
        [Windows.Forms.Clipboard]::GetText() | Set-Content "$public\sandbox-remote-clip.txt"
    } catch { }
    try { Get-Date -Format o | Set-Content "$public\sandbox-remote-alive.txt" } catch { }
})
$timer.Start()
$form.Add_Shown({ $form.Activate(); $null = $box.Focus() })
[Windows.Forms.Application]::Run($form)

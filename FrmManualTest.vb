Imports System.IO
Imports System.Linq
Imports System.Diagnostics
Imports System.Globalization
Imports System.Text
Imports System.Text.RegularExpressions

Partial Public Class FrmManualTest

    Private ReadOnly channelButtons As New Dictionary(Of Integer, CheckBox)()
    Private ReadOnly selectedChannels As New HashSet(Of Integer)()
    Private ReadOnly debugMode As Boolean
    Private isManualTesting As Boolean

    Public Sub New()
        Me.New(False)
    End Sub

    Public Sub New(debugMode As Boolean)
        Me.debugMode = debugMode
        InitializeComponent()
        PopulateChannelMatrix()
        UpdateSelectionSummary()
        If debugMode Then
            txtTrayCode.Enabled = False
            btnGetBarcode.Enabled = False
            lblBarcodeStatus.Text = "调试模式：启动时自动生成测试条码"
        End If
    End Sub

    Private Sub CloseManualTestForm(sender As Object, e As EventArgs) Handles btnClose.Click
        Me.Close()
    End Sub

    Private Sub ClampClose(sender As Object, e As EventArgs)
        OperateClamp(True)
    End Sub

    Private Sub ClampOpen(sender As Object, e As EventArgs)
        OperateClamp(False)
    End Sub

    Private Sub OperateClamp(closeClamp As Boolean)
        If isManualTesting OrElse isRuning Then
            MsgBox("测试进行中，暂不能操作夹具。", vbOKOnly, "提示")
            Return
        End If

        If plcAutomaticModeActive Then
            lblStatus.Text = "PLC由自动测试流程占用"
            MsgBox("自动测试流程运行中，暂不能手动操作夹具。", vbOKOnly, "夹具控制")
            Return
        End If

        If Not plcConnected OrElse plcController Is Nothing Then
            lblStatus.Text = "PLC未连接"
            MsgBox("PLC未连接，无法控制夹具。", vbOKOnly, "夹具控制")
            Return
        End If

        Try
            Dim commandAccepted As Boolean = If(closeClamp, plcController.CloseTray(), plcController.OpenTray())
            Dim actualClosed As Boolean = plcController.ReadTrayStatus()
            Dim expectedClosed As Boolean = closeClamp
            If commandAccepted AndAlso actualClosed = expectedClosed Then
                lblStatus.Text = If(closeClamp, "夹具已压合", "夹具已松开")
                Return
            End If

            lblStatus.Text = "夹具动作失败"
            MsgBox(If(closeClamp, "夹具压合失败，请检查 PLC 和气缸。", "夹具松开失败，请检查 PLC 和气缸。"), vbOKOnly, "夹具控制")
        Catch ex As Exception
            lblStatus.Text = "夹具通讯失败"
            WriteManualLog("夹具控制失败：" & ex.Message)
            MsgBox("夹具控制失败：" & ex.Message, vbOKOnly, "夹具控制")
        End Try
    End Sub

    Private Sub PopulateChannelMatrix()
        For channel As Integer = 1 To 256
            Dim box As New CheckBox()
            box.Appearance = Appearance.Button
            box.Text = channel.ToString()
            box.TextAlign = ContentAlignment.MiddleCenter
            box.Dock = DockStyle.Fill
            box.Margin = New Padding(2)
            box.Tag = channel
            box.BackColor = GetUnselectedChannelColor(channel)
            box.FlatStyle = FlatStyle.Standard

            Dim deviceChannel As Integer = TrayChannelMapping.ToDeviceChannel(channel)
            Dim localChannel As Integer = If(deviceChannel <= 128, deviceChannel, deviceChannel - 128)
            If deviceChannel <= 128 Then
                channelToolTip.SetToolTip(box, "G1 CH" & localChannel.ToString())
            Else
                channelToolTip.SetToolTip(box, "G2 本地 CH" & localChannel.ToString())
            End If

            AddHandler box.CheckedChanged, AddressOf ChannelCheckedChanged
            channelButtons(channel) = box
            matrixPanel.Controls.Add(box, (channel - 1) Mod 16, (channel - 1) \ 16)
        Next
    End Sub

    Private Sub ChannelCheckedChanged(sender As Object, e As EventArgs)
        Dim box As CheckBox = CType(sender, CheckBox)
        Dim channel As Integer = CInt(box.Tag)

        If box.Checked Then
            selectedChannels.Add(channel)
            box.BackColor = Color.LightSkyBlue
        Else
            selectedChannels.Remove(channel)
            box.BackColor = GetUnselectedChannelColor(channel)
        End If

        UpdateSelectionSummary()
    End Sub

    Private Function GetUnselectedChannelColor(channel As Integer) As Color
        If TrayChannelMapping.ToDeviceChannel(channel) <= 128 Then
            Return Color.AliceBlue
        End If
        Return Color.Honeydew
    End Function

    Private Sub SetChannelChecked(channel As Integer, checked As Boolean)
        If channelButtons.ContainsKey(channel) Then
            channelButtons(channel).Checked = checked
        End If
    End Sub

    Private Sub SelectAllChannels(sender As Object, e As EventArgs) Handles btnSelectAll.Click
        For channel As Integer = 1 To 256
            SetChannelChecked(channel, True)
        Next
    End Sub

    Private Sub ClearSelection(sender As Object, e As EventArgs) Handles btnClearSelection.Click
        For channel As Integer = 1 To 256
            SetChannelChecked(channel, False)
        Next
    End Sub

    Private Sub InvertSelection(sender As Object, e As EventArgs) Handles btnInvertSelection.Click
        For channel As Integer = 1 To 256
            SetChannelChecked(channel, Not channelButtons(channel).Checked)
        Next
    End Sub

    Private Sub SelectG1Channels(sender As Object, e As EventArgs) Handles btnSelectG1.Click
        For deviceChannel As Integer = 1 To 128
            SetChannelChecked(TrayChannelMapping.ToStandardChannel(deviceChannel), True)
        Next
    End Sub

    Private Sub SelectG2Channels(sender As Object, e As EventArgs) Handles btnSelectG2.Click
        For deviceChannel As Integer = 129 To 256
            SetChannelChecked(TrayChannelMapping.ToStandardChannel(deviceChannel), True)
        Next
    End Sub

    Private Sub UpdateSelectionSummary()
        Dim total As Integer = selectedChannels.Count
        Dim g1 As Integer = selectedChannels.Where(Function(channel) TrayChannelMapping.ToDeviceChannel(channel) <= 128).Count()
        Dim g2 As Integer = total - g1
        Dim expectedHioki As Integer = g1 + g2
        Dim expectedDmm As Integer = g2 + g1

        If lblSummary IsNot Nothing Then
            lblSummary.Text = String.Format("已选 {0}/256；G1 {1}；G2 {2}；3562 {3}；34461 {4}", total, g1, g2, expectedHioki, expectedDmm)
        End If
    End Sub

    Private Sub AddRangeSelection(sender As Object, e As EventArgs) Handles btnAddRange.Click
        Dim startChannel As Integer
        Dim endChannel As Integer

        If Not Integer.TryParse(txtRangeStart.Text.Trim(), startChannel) OrElse
           Not Integer.TryParse(txtRangeEnd.Text.Trim(), endChannel) Then
            MsgBox("起始通道和结束通道必须是整数。", vbOKOnly, "提示")
            Return
        End If

        If startChannel < 1 OrElse startChannel > 256 OrElse endChannel < 1 OrElse endChannel > 256 Then
            MsgBox("通道范围必须在 1 到 256 之间。", vbOKOnly, "提示")
            Return
        End If

        If startChannel > endChannel Then
            MsgBox("起始通道不能大于结束通道。", vbOKOnly, "提示")
            Return
        End If

        For channel As Integer = startChannel To endChannel
            SetChannelChecked(channel, True)
        Next
    End Sub

    Private Function ParseChannelList(input As String, ByRef invalidItems As List(Of String)) As List(Of Integer)
        invalidItems = New List(Of String)()
        Dim channels As New List(Of Integer)()
        Dim normalized As String = input.ToUpperInvariant().
            Replace("CH", "").
            Replace("，", ",").
            Replace("、", ",").
            Replace(";", ",").
            Replace("；", ",")

        Dim parts As String() = Regex.Split(normalized, "[,\s]+")
        For Each raw As String In parts
            Dim token As String = raw.Trim()
            If token = "" Then
                Continue For
            End If

            Dim channel As Integer
            If Not Integer.TryParse(token, channel) OrElse channel < 1 OrElse channel > 256 Then
                invalidItems.Add(raw)
            Else
                channels.Add(channel)
            End If
        Next

        Return channels.Distinct().OrderBy(Function(channel) channel).ToList()
    End Function

    Private Sub AddListSelection(sender As Object, e As EventArgs) Handles btnAddList.Click
        Dim invalidItems As List(Of String) = Nothing
        Dim channels As List(Of Integer) = ParseChannelList(txtChannelList.Text, invalidItems)

        If invalidItems.Count > 0 Then
            MsgBox("以下通道无效：" & String.Join(", ", invalidItems), vbOKOnly, "提示")
            Return
        End If

        If channels.Count = 0 Then
            MsgBox("请输入至少一个通道。", vbOKOnly, "提示")
            Return
        End If

        For Each channel As Integer In channels
            SetChannelChecked(channel, True)
        Next
    End Sub

    Private Function GetSelectedChannels() As List(Of Integer)
        Return selectedChannels.OrderBy(Function(channel) channel).ToList()
    End Function

    Private Sub SetTestingState(testing As Boolean, statusText As String)
        isManualTesting = testing
        isRuning = testing
        lblStatus.Text = statusText

        btnStart.Enabled = Not testing
        If btnMultiple IsNot Nothing Then btnMultiple.Enabled = Not testing
        If nudRepeatCount IsNot Nothing Then nudRepeatCount.Enabled = Not testing
        btnExport.Enabled = Not testing AndAlso resultGrid IsNot Nothing AndAlso resultGrid.Rows.Count > 0
        btnClose.Enabled = Not testing
        If commandPanel IsNot Nothing Then
            For Each control As Control In commandPanel.Controls
                control.Enabled = Not testing
            Next
        End If
        txtTrayCode.Enabled = Not testing AndAlso Not debugMode
        btnGetBarcode.Enabled = Not testing AndAlso Not debugMode
        If matrixPanel IsNot Nothing Then
            For Each control As Control In matrixPanel.Controls
                control.Enabled = Not testing
            Next
        End If
    End Sub

    Private Sub ExportManualTestResults(sender As Object, e As EventArgs) Handles btnExport.Click
        If resultGrid Is Nothing OrElse resultGrid.Rows.Count = 0 Then
            MsgBox("当前没有可导出的测试结果。", vbOKOnly, "导出结果")
            Return
        End If

        Dim defaultName As String = "ManualTest_" & DateTime.Now.ToString("yyyyMMdd_HHmmss")
        Try
            Dim outputDirectory As String = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "testData")
            Directory.CreateDirectory(outputDirectory)
            Dim outputPath As String
            Using dialog As New SaveFileDialog With {
                .Title = "导出测试结果",
                .InitialDirectory = outputDirectory,
                .FileName = defaultName,
                .Filter = "Excel 工作簿 (*.xlsx)|*.xlsx|CSV（UTF-8） (*.csv)|*.csv",
                .DefaultExt = "xlsx",
                .RestoreDirectory = True,
                .OverwritePrompt = True
            }
                If dialog.ShowDialog(Me) <> DialogResult.OK Then Return
                outputPath = dialog.FileName
            End Using

            Dim values = GetManualExportValues()
            Select Case Path.GetExtension(outputPath).ToLowerInvariant()
                Case ".xlsx"
                    Using writer As New ManualTestWorkbookWriter(outputPath, DateTime.Now)
                        writer.SaveSingleResult(values)
                    End Using
                Case ".csv"
                    SaveManualResultCsv(outputPath, values)
                Case Else
                    Throw New InvalidOperationException("文件扩展名必须为 .xlsx 或 .csv。")
            End Select
            lblStatus.Text = "结果已导出：" & Path.GetFileName(outputPath)
            WriteManualLog("导出测试结果：" & outputPath & "，行数=" & resultGrid.Rows.Count.ToString())
            Try
                Process.Start(New ProcessStartInfo(outputPath) With {.UseShellExecute = True})
            Catch openException As Exception
                WriteManualLog("结果已保存但自动打开失败：" & openException.Message)
                MsgBox("文件已保存，但自动打开失败：" & openException.Message & Environment.NewLine & outputPath,
                       vbOKOnly,
                       "文件已保存")
                Return
            End Try

            MsgBox("测试结果已导出并打开：" & outputPath, vbOKOnly, "导出完成")
        Catch ex As Exception
            WriteManualLog("导出测试结果失败：" & ex.ToString())
            MsgBox("导出测试结果失败：" & ex.Message, vbOKOnly, "导出失败")
        End Try
    End Sub

    Private Function GetManualExportValues() As Object(,)
        Dim values(resultGrid.Rows.Count, resultGrid.Columns.Count) As Object
        For Each column As DataGridViewColumn In resultGrid.Columns
            values(0, column.Index) = column.HeaderText
        Next
        values(0, resultGrid.Columns.Count) = "维修通道"

        For Each row As DataGridViewRow In resultGrid.Rows
            For Each cell As DataGridViewCell In row.Cells
                Dim value = Convert.ToString(cell.Value, CultureInfo.CurrentCulture)
                Dim number As Double
                If (cell.ColumnIndex = 3 OrElse cell.ColumnIndex = 4) AndAlso
                   Double.TryParse(value, NumberStyles.Float, CultureInfo.CurrentCulture, number) Then
                    values(row.Index + 1, cell.ColumnIndex) = number
                Else
                    values(row.Index + 1, cell.ColumnIndex) = value
                End If
            Next
            If Not TypeOf row.Tag Is Integer Then Throw New InvalidOperationException("测试结果缺少对应的设备通道号。")
            values(row.Index + 1, resultGrid.Columns.Count) = CInt(row.Tag)
        Next
        Return values
    End Function

    Private Shared Sub SaveManualResultCsv(outputPath As String, values As Object(,))
        Dim csv As New StringBuilder()
        For row As Integer = 0 To values.GetUpperBound(0)
            Dim fields As New List(Of String)()
            For column As Integer = 0 To values.GetUpperBound(1)
                Dim value = values(row, column)
                Dim field = If(TypeOf value Is Double,
                               Convert.ToDouble(value).ToString("0.0000", CultureInfo.CurrentCulture),
                               Convert.ToString(value, CultureInfo.CurrentCulture))
                fields.Add(EscapeCsvField(field))
            Next
            csv.AppendLine(String.Join(",", fields))
        Next
        File.WriteAllText(outputPath, csv.ToString(), New System.Text.UTF8Encoding(True))
    End Sub

    Private Shared Function EscapeCsvField(value As String) As String
        Dim text As String = If(value, String.Empty)
        Dim quote As String = ChrW(34).ToString()
        If text.Contains(",") OrElse text.Contains(quote) OrElse text.Contains(vbCr) OrElse text.Contains(vbLf) Then
            Return quote & text.Replace(quote, quote & quote) & quote
        End If
        Return text
    End Function

    Private Sub WriteManualLog(message As String)
        AppLog.Write("ManualTest", message)
    End Sub

    Protected Overrides Sub OnFormClosing(e As FormClosingEventArgs)
        If isManualTesting Then
            MsgBox("手动测试正在进行，请等待测试完成。", vbOKOnly, "提示")
            e.Cancel = True
            Return
        End If

        MyBase.OnFormClosing(e)
    End Sub
End Class

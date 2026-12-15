Imports System.Data
Imports System.Data.SqlClient
Imports System.Threading
Imports Newtonsoft.Json

Friend NotInheritable Class MesDatabaseService
    Friend Const UploadType As String = "MesGradeData"
    Private ReadOnly connectionString As String
    Private Shared workerRunning As Integer

    Public Sub New(settings As Initset)
        Dim builder As New SqlConnectionStringBuilder With {
            .DataSource = settings.MesDatabaseServer,
            .InitialCatalog = settings.MesDatabaseName,
            .UserID = settings.MesDatabaseUser,
            .Password = settings.MesDatabasePassword,
            .ConnectTimeout = 5,
            .PersistSecurityInfo = False
        }
        connectionString = builder.ConnectionString
    End Sub

    Public Sub CheckConnection()
        Using connection As New SqlConnection(connectionString)
            connection.Open()
        End Using
    End Sub

    Public Function GetTrayCells(trayCode As String) As DataTable
        If String.IsNullOrWhiteSpace(trayCode) OrElse trayCode.Length > 32 Then
            Throw New ArgumentException("MES 托盘号必须为 1 至 32 个字符。", NameOf(trayCode))
        End If

        Const sql As String = "SELECT Tf_ChannelNo AS ChannelNo, Tf_CellSn AS BatteryCode " &
                              "FROM dbo.TB_After_GradeData WHERE Tf_TrayId = @TrayCode ORDER BY Tf_ChannelNo;"
        Using connection As New SqlConnection(connectionString),
              command As New SqlCommand(sql, connection),
              adapter As New SqlDataAdapter(command)
            command.CommandTimeout = 5
            command.Parameters.Add("@TrayCode", SqlDbType.VarChar, 32).Value = trayCode
            Dim cells As New DataTable()
            adapter.Fill(cells)
            Return cells
        End Using
    End Function

    Public Shared Sub SendPending()
        If ApplicationShuttingDown OrElse Interlocked.Exchange(workerRunning, 1) <> 0 Then Return
        Try
            Dim settings As Initset = Initsetting
            If Not settings.MesDatabaseAutoUpload Then Return
            Using local As New OcvDataService()
                Dim pending As DataTable = local.ClaimNextMesGradeUpload()
                If pending.Rows.Count = 0 Then Return
                Dim row As DataRow = pending.Rows(0)
                Dim uploadId As Long = Convert.ToInt64(row("UploadOutboxId"))
                Try
                    Dim batch = JsonConvert.DeserializeObject(Of MesGradeBatch)(Convert.ToString(row("PayloadJson")))
                    Dim mes As New MesDatabaseService(settings)
                    mes.WriteResults(batch)
                    local.MarkUploadSent(uploadId)
                Catch ex As Exception
                    local.MarkUploadFailed(uploadId, ex.Message)
                    AppLog.Write(UploadType, "MES 结果待重试，队列编号 " & uploadId & "：" & ex.Message)
                    Return
                End Try
                AppLog.Write(UploadType, "MES 同步成功，队列编号 " & uploadId)
            End Using
        Catch ex As Exception
            AppLog.Write(UploadType, "处理 MES 同步队列失败：" & ex.Message)
        Finally
            Interlocked.Exchange(workerRunning, 0)
        End Try
    End Sub

    Private Sub WriteResults(batch As MesGradeBatch)
        Dim stage As String
        Dim differenceUpdate As String = ""
        Select Case batch.StageCode
            Case "OCV0"
                stage = "0"
            Case "OCV1"
                stage = "1"
                differenceUpdate = ", tf_DOcv1 = COALESCE(source.Voltage - target.tf_Ocv2, target.tf_DOcv1)"
            Case "OCV2"
                stage = "2"
                differenceUpdate = ", tf_DOcv1 = COALESCE(target.tf_Ocv1 - source.Voltage, target.tf_DOcv1)"
            Case Else
                Throw New InvalidOperationException("不支持的 MES OCV 阶段：" & batch.StageCode)
        End Select

        '阶段名来自上面的固定列表，数值和条码通过临时表传入。
        Dim voltageColumn As String = "tf_Ocv" & stage
        Dim resistanceColumn As String = "tf_IR" & stage
        Using data As New DataTable()
            data.Columns.Add("CellSn", GetType(String))
            data.Columns.Add("ChannelNo", GetType(Integer))
            data.Columns.Add("Voltage", GetType(Double))
            data.Columns.Add("Resistance", GetType(Double))
            For Each cell In batch.Cells
                If String.IsNullOrWhiteSpace(cell.BatteryCode) OrElse cell.BatteryCode.Length > 32 Then
                    Throw New InvalidOperationException("MES 电芯条码必须为 1 至 32 个字符。")
                End If
                data.Rows.Add(cell.BatteryCode, cell.ChannelNo,
                              If(cell.VoltageVolt.HasValue, CObj(cell.VoltageVolt.Value), DBNull.Value),
                              If(cell.FinalResistanceMilliohm.HasValue, CObj(cell.FinalResistanceMilliohm.Value), DBNull.Value))
            Next

            Using connection As New SqlConnection(connectionString)
                connection.Open()
                Using transaction = connection.BeginTransaction(IsolationLevel.Serializable),
                      command As New SqlCommand("CREATE TABLE #OcvResults (CellSn varchar(32) COLLATE DATABASE_DEFAULT PRIMARY KEY, ChannelNo int NOT NULL, Voltage float NULL, Resistance float NULL);", connection, transaction)
                    command.CommandTimeout = 15
                    command.ExecuteNonQuery()
                    Using copy As New SqlBulkCopy(connection, SqlBulkCopyOptions.Default, transaction)
                        copy.DestinationTableName = "#OcvResults"
                        copy.BulkCopyTimeout = 15
                        copy.WriteToServer(data)
                    End Using
                    command.Parameters.Add("@TrayCode", SqlDbType.VarChar, 32).Value = batch.TrayCode
                    command.CommandText =
                        "UPDATE target SET Tf_TrayId = @TrayCode, Tf_ChannelNo = source.ChannelNo, " &
                        voltageColumn & " = COALESCE(source.Voltage, target." & voltageColumn & "), " &
                        resistanceColumn & " = COALESCE(source.Resistance, target." & resistanceColumn & ")" & differenceUpdate &
                        " FROM dbo.TB_After_GradeData target WITH (UPDLOCK, HOLDLOCK) " &
                        "JOIN #OcvResults source ON source.CellSn = target.Tf_CellSn; " &
                        "INSERT dbo.TB_After_GradeData (Tf_CellSn, Tf_TrayId, Tf_ChannelNo, " & voltageColumn & ", " & resistanceColumn & ") " &
                        "SELECT source.CellSn, @TrayCode, source.ChannelNo, source.Voltage, source.Resistance FROM #OcvResults source " &
                        "WHERE NOT EXISTS (SELECT 1 FROM dbo.TB_After_GradeData WITH (UPDLOCK, HOLDLOCK) WHERE Tf_CellSn = source.CellSn);"
                    command.ExecuteNonQuery()
                    transaction.Commit()
                End Using
            End Using
        End Using
    End Sub
End Class

Friend Class MesGradeBatch
    Public Property TrayCode As String
    Public Property StageCode As String
    Public Property Cells As List(Of MesGradeCell)

    Public Shared Function FromResults(trayCode As String, stageCode As String,
                                       results As IEnumerable(Of OcvTestResultInput)) As MesGradeBatch
        Return New MesGradeBatch With {
            .TrayCode = trayCode.Trim(),
            .StageCode = stageCode,
            .Cells = results.Select(Function(result) New MesGradeCell With {
                .BatteryCode = result.BatteryCode,
                .ChannelNo = result.ChannelNo,
                .VoltageVolt = result.VoltageVolt,
                .FinalResistanceMilliohm = result.FinalResistanceMilliohm
            }).ToList()
        }
    End Function
End Class

Friend Class MesGradeCell
    Public Property BatteryCode As String
    Public Property ChannelNo As Integer
    Public Property VoltageVolt As Decimal?
    Public Property FinalResistanceMilliohm As Decimal?
End Class

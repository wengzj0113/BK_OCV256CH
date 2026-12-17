Imports System.Collections.Generic
Imports System.Linq
Imports System.Threading

Public Interface IAutomaticTestHost
    Function IsAutomaticModeEnabled() As Boolean
    Function IsDebugModeEnabled() As Boolean
    Function CanStartAutomaticTest() As Boolean
    Function ValidateTrayCode(ByVal trayCode As String) As Boolean
    Function GetNeedNgRetest() As Boolean ' btnNeedNGRetest.Checked
    Function GetRetestRoundCount() As Integer ' cmbRetestNum.Value
    Function RequiresNgSorting() As Boolean
    Sub SetTrayCode(ByVal trayCode As String) ' UI adapter assigns txtTray.Text
    Sub PrepareAutomaticTray(ByVal trayCode As String)
    Sub RequestManualTrayCode(ByVal accepted As Action(Of String), ByVal cancelled As Action)
    Sub StartInitialPass(ByVal completed As Action(Of TestPassResult), ByVal failed As Action(Of Exception))
    Sub StartRetestPass(ByVal channels As IReadOnlyList(Of Integer), ByVal retestRound As Integer, ByVal completed As Action(Of TestPassResult), ByVal failed As Action(Of Exception))
    Function PublishFinalCycle(ByVal cycle As AutomaticTestCycle) As Boolean
    Sub ReportAutomaticStatus(ByVal message As String)
    Sub ReportAutomaticEvent(ByVal message As String)
End Interface

Public Interface IManualTestHost
    Function IsManualModeEnabled() As Boolean
    Sub EnsureManualTestReady()
    Sub PrepareManualTray(ByVal trayCode As String, ByVal channels As IReadOnlyList(Of Integer))
    Sub StartManualInitialPass(ByVal trayCode As String,
                               ByVal channels As IReadOnlyList(Of Integer),
                               ByVal canStart As Func(Of Boolean),
                               ByVal completed As Action(Of TestPassResult),
                               ByVal failed As Action(Of Exception))
End Interface

Public Interface IManualNgPointRetestHost
    Sub StartNgPointRetest(ByVal trayCode As String,
                          ByVal channels As IReadOnlyList(Of Integer),
                          ByVal canStart As Func(Of Boolean),
                          ByVal completed As Action(Of TestPassResult),
                          ByVal failed As Action(Of Exception))
End Interface

Public Interface IPreparedTrayChannelsProvider
    Function GetPreparedTrayMeasurementChannels() As IReadOnlyList(Of Integer)
End Interface

Public Interface IPlcSmokeMonitorHost
    Sub ReportPlcSmokeInput(ByVal inputHigh As Boolean, ByVal observedAtUtc As DateTime)
    Sub ReportPlcSmokeInputReadFailure(ByVal message As String, ByVal observedAtUtc As DateTime)
End Interface

Public Class PlcAutomaticTestCoordinator
    Implements IDisposable

    Private ReadOnly plc As IPlcAutomationClient
    Private ReadOnly scanner As ITrayScannerClient
    Private ReadOnly host As IAutomaticTestHost
    Private ReadOnly connectionStatusChanged As Action(Of String)
    Private lastConnectionStatus As String = String.Empty
    Private ReadOnly stateLock As New Object()
    Private ReadOnly lastReportedRegisterValues As New Dictionary(Of String, Boolean)(StringComparer.Ordinal)
    Private ReadOnly consecutiveRegisterReadFailures As New Dictionary(Of String, Integer)(StringComparer.Ordinal)
    Private Const RegisterReadFailureSummaryInterval As Integer = 10
    Private Const SmokeInputPollIntervalMs As Integer = 2000
    Private lastSmokeInputPollAtUtc As DateTime = DateTime.MinValue
    Private lastSmokeInputReadSucceeded As Boolean
    Private ReadOnly cycle As New AutomaticTestCycle()
    Private manualPolling As Boolean
    Private manualCycleRequestInProgress As Boolean
    'OCV0 can keep one completed-result handoff pending while the next tray cycle proceeds.
    Private pendingNgSelection As PendingNgSelection
    Private completedTrayWithoutSorting As String = String.Empty
    Private waitingForIdleInputs As Boolean = True
    Private idleInputWaitMessage As String = String.Empty
    'Accept each asserted request once until the PLC clears it.
    Private r150RequestConsumed As Boolean
    Private r151RequestConsumed As Boolean
    Private r152RequestConsumed As Boolean
    Private trayRequestPending As Boolean
    Private testRequestPending As Boolean
    Private sortingRequestPending As Boolean
    Private sortingRequestTestStateAtCapture As PlcR152TestState = PlcR152TestState.NoTestStarted
    Private trayPreparationInProgress As Boolean
    Private manualTrayCodePending As Boolean
    Private manualTrayCodeGeneration As Integer
    Private nextTrayScanRetryAtUtc As DateTime = DateTime.MinValue
    Private trayConfirmationPending As Boolean
    Private r160WriteInProgress As Boolean
    Private r161WriteInProgress As Boolean
    Private testPrerequisiteWaitingReported As Boolean
    Private testTrayConfirmationWaitingReported As Boolean
    Private sortingRequestWaitingReported As Boolean
    Private trayRequestBlockedReason As String = String.Empty
    Private trayPreparationRecoveryCode As String = String.Empty
    Private trayPreparationRetryPending As Boolean
    Private pollTimer As Timer
    Private pollBusy As Integer
    Private stopped As Boolean
    Private requestGeneration As Integer
    Private pauseAtBoundaryState As Integer
    Private boundaryPauseCallback As Action
    Private currentState As PlcAutomaticTestState = PlcAutomaticTestState.Idle

    Public Sub New(ByVal plcClient As IPlcAutomationClient,
                   ByVal scannerClient As ITrayScannerClient,
                   ByVal testHost As IAutomaticTestHost,
                   Optional ByVal statusChanged As Action(Of String) = Nothing)
        If plcClient Is Nothing Then Throw New ArgumentNullException(NameOf(plcClient))
        If testHost Is Nothing Then Throw New ArgumentNullException(NameOf(testHost))
        plc = plcClient
        scanner = scannerClient
        host = testHost
        connectionStatusChanged = statusChanged
    End Sub

    Public ReadOnly Property State As PlcAutomaticTestState
        Get
            SyncLock stateLock
                Return currentState
            End SyncLock
        End Get
    End Property

    Public ReadOnly Property IsCycleOccupied As Boolean
        Get
            SyncLock stateLock
                Return IsCycleOccupiedLocked()
            End SyncLock
        End Get
    End Property

    Public ReadOnly Property IsPausedAtCycleBoundary As Boolean
        Get
            Return Volatile.Read(pauseAtBoundaryState) = 2
        End Get
    End Property

    Public Sub RequestPauseAtCycleBoundary(ByVal pausedCallback As Action)
        If pausedCallback Is Nothing Then Throw New ArgumentNullException(NameOf(pausedCallback))
        SyncLock stateLock
            If stopped Then Throw New ObjectDisposedException(NameOf(PlcAutomaticTestCoordinator))
            boundaryPauseCallback = pausedCallback
            Interlocked.Exchange(pauseAtBoundaryState, 1)
        End SyncLock
        TryCompleteBoundaryPause()
    End Sub

    Public Sub ResumeAfterPause()
        SyncLock stateLock
            If stopped Then Return
            boundaryPauseCallback = Nothing
            Interlocked.Exchange(pauseAtBoundaryState, 0)
        End SyncLock
    End Sub

    Public Sub Start()
        SyncLock stateLock
            If stopped Then Throw New ObjectDisposedException(NameOf(PlcAutomaticTestCoordinator))
            If pollTimer IsNot Nothing Then Return
            If scanner Is Nothing Then Throw New InvalidOperationException("自动测试需要扫码器客户端。")
            manualPolling = False
            plc.Open()
            scanner.Open()
            pollTimer = New Timer(AddressOf Poll, Nothing, 1000, 1000)
        End SyncLock
        host.ReportAutomaticStatus("PLC自动流程已启动")
        ReportConnectionStatus("串口已开，待响应")
        ReportAutomaticEventSafely("自动流程启动")
    End Sub

    Public Sub StartManual()
        SyncLock stateLock
            If stopped Then Throw New ObjectDisposedException(NameOf(PlcAutomaticTestCoordinator))
            If pollTimer IsNot Nothing Then Return
            manualPolling = True
            plc.Open()
            pollTimer = New Timer(AddressOf Poll, Nothing, 1000, 1000)
        End SyncLock
        host.ReportAutomaticStatus("手动测试 PLC 周期已就绪，等待操作员启动")
        ReportConnectionStatus("串口已开，待响应")
        ReportAutomaticEventSafely("手动测试流程已启动，等待主页面启动测试")
    End Sub

    Public Sub [Stop]()
        SyncLock stateLock
            stopped = True
            manualPolling = False
            manualCycleRequestInProgress = False
            boundaryPauseCallback = Nothing
            Interlocked.Exchange(pauseAtBoundaryState, 0)
            If pollTimer IsNot Nothing Then
                pollTimer.Dispose()
                pollTimer = Nothing
            End If
            currentState = PlcAutomaticTestState.Fault
        End SyncLock
        Try
            If scanner IsNot Nothing Then scanner.Close()
        Finally
            plc.Close()
            ReportConnectionStatus("未连接")
        End Try
    End Sub

    Public Function RequestManualCycle(ByVal trayCode As String,
                                       ByVal selectedChannels As IEnumerable(Of Integer)) As Boolean
        Return RequestManualCycleCore(trayCode, selectedChannels, False)
    End Function

    Public Function RequestNgPointRetest(ByVal trayCode As String,
                                         ByVal channels As IEnumerable(Of Integer)) As Boolean
        If Not TypeOf host Is IManualNgPointRetestHost Then Throw New InvalidOperationException("当前测试宿主不支持NG点测试。")
        Return RequestManualCycleCore(trayCode, channels, True)
    End Function

    Private Function RequestManualCycleCore(ByVal trayCode As String,
                                            ByVal selectedChannels As IEnumerable(Of Integer),
                                            ByVal isNgPointRetest As Boolean) As Boolean
        Dim manualHost As IManualTestHost = TryCast(host, IManualTestHost)
        If manualHost Is Nothing Then Throw New InvalidOperationException("当前测试宿主不支持手动 PLC 测试周期。")
        If Not manualPolling OrElse Not manualHost.IsManualModeEnabled() Then
            Throw New InvalidOperationException("请先切换到主测试页手动模式。")
        End If

        Dim normalizedTrayCode As String = If(trayCode, String.Empty).Trim()
        If Not host.ValidateTrayCode(normalizedTrayCode) Then
            Throw New InvalidOperationException("托盘码为空或长度不符合设置。")
        End If

        Dim requestedChannels As List(Of Integer) = If(selectedChannels, Enumerable.Empty(Of Integer)()).ToList()
        If requestedChannels.Count = 0 Then Throw New InvalidOperationException("请先选择至少一个待测试通道。")
        If requestedChannels.Any(Function(channel) channel < 1 OrElse channel > 256) Then
            Throw New InvalidOperationException("所选通道超出有效范围 1–256。")
        End If
        If requestedChannels.Distinct().Count() <> requestedChannels.Count Then
            Throw New InvalidOperationException("所选通道包含重复通道。")
        End If
        Dim requestedChannelSnapshot As IReadOnlyList(Of Integer) = Array.AsReadOnly(requestedChannels.OrderBy(Function(channel) channel).ToArray())

        Dim manualGeneration As Integer
        Dim previousNgSelection As PendingNgSelection
        SyncLock stateLock
            If stopped Then Throw New ObjectDisposedException(NameOf(PlcAutomaticTestCoordinator))
            If manualCycleRequestInProgress OrElse IsCycleOccupiedLocked() OrElse currentState <> PlcAutomaticTestState.Idle Then Return False
            If isNgPointRetest AndAlso pendingNgSelection IsNot Nothing AndAlso
               Not String.Equals(pendingNgSelection.TrayCode, normalizedTrayCode, StringComparison.Ordinal) Then Return False
            manualCycleRequestInProgress = True
            manualGeneration = requestGeneration
            previousNgSelection = pendingNgSelection
        End SyncLock

        Try
            manualHost.EnsureManualTestReady()
            host.SetTrayCode(normalizedTrayCode)
            If Not isNgPointRetest Then manualHost.PrepareManualTray(normalizedTrayCode, requestedChannelSnapshot)
            Dim preparedChannelProvider As IPreparedTrayChannelsProvider = TryCast(host, IPreparedTrayChannelsProvider)
            Dim preparedChannels As IReadOnlyList(Of Integer)
            If isNgPointRetest OrElse preparedChannelProvider Is Nothing Then
                preparedChannels = requestedChannelSnapshot
            Else
                preparedChannels = preparedChannelProvider.GetPreparedTrayMeasurementChannels()
            End If
            If preparedChannels Is Nothing OrElse preparedChannels.Count = 0 Then
                Throw New NoTestableTrayChannelsException("所选通道没有有效电芯码。")
            End If
            Dim requestedChannelSet As New HashSet(Of Integer)(requestedChannelSnapshot)
            If preparedChannels.Any(Function(channel) Not requestedChannelSet.Contains(channel)) Then
                Throw New InvalidOperationException("手动托盘准备返回了未选择的通道。")
            End If
            Dim channelSnapshot As IReadOnlyList(Of Integer) = Array.AsReadOnly(
                preparedChannels.Distinct().OrderBy(Function(channel) channel).ToArray())

            SyncLock stateLock
                If stopped OrElse requestGeneration <> manualGeneration OrElse
                   (isNgPointRetest AndAlso (sortingRequestPending OrElse currentState <> PlcAutomaticTestState.Idle OrElse
                                            Not Object.ReferenceEquals(previousNgSelection, pendingNgSelection))) Then
                    manualCycleRequestInProgress = False
                    Return False
                End If
                cycle.TrayCode = normalizedTrayCode
                cycle.IsManualCycle = True
                cycle.IsNgPointRetest = isNgPointRetest
                cycle.MeasurementChannels = channelSnapshot
                trayConfirmationPending = True
                trayPreparationRecoveryCode = String.Empty
                trayPreparationRetryPending = False
                manualCycleRequestInProgress = False
            End SyncLock
            MoveTo(PlcAutomaticTestState.PreparingTest, "手动托盘准备完成，等待发送 R160=1")
            ReportAutomaticEventSafely(String.Format("手动测试启动请求已接受，托盘码和{0}个有效通道已冻结", channelSnapshot.Count))
            Return True
        Catch
            SyncLock stateLock
                manualCycleRequestInProgress = False
                If String.IsNullOrWhiteSpace(cycle.TrayCode) AndAlso Not stopped Then currentState = PlcAutomaticTestState.Idle
            End SyncLock
            Throw
        End Try
    End Function

    Private Function IsCycleOccupiedLocked() As Boolean
        'A pending NG handoff is independent of the active tray cycle and remains tracked until R162 completes it.
        Return manualCycleRequestInProgress OrElse
               trayRequestPending OrElse testRequestPending OrElse sortingRequestPending OrElse
               trayPreparationInProgress OrElse trayConfirmationPending OrElse r160WriteInProgress OrElse
               r161WriteInProgress OrElse Not String.IsNullOrWhiteSpace(cycle.TrayCode) OrElse
               cycle.TestStarted OrElse cycle.FinalResultPublished
    End Function

    Private Sub Poll(ByVal state As Object)
        If Interlocked.Exchange(pollBusy, 1) = 1 Then Return
        Try
            If stopped Then Return
            Dim pollGeneration As Integer
            SyncLock stateLock
                pollGeneration = requestGeneration
            End SyncLock
            Dim smokeReadSucceeded As Boolean = PollSmokeInputIfDue()
            If stopped Then Return
            Dim automaticModeEnabled As Boolean = host.IsAutomaticModeEnabled()
            Dim manualHost As IManualTestHost = TryCast(host, IManualTestHost)
            Dim manualModeEnabled As Boolean = manualPolling AndAlso manualHost IsNot Nothing AndAlso manualHost.IsManualModeEnabled()
            If Not automaticModeEnabled AndAlso Not manualModeEnabled Then Return
            If Volatile.Read(pauseAtBoundaryState) = 2 Then Return
            If Volatile.Read(pauseAtBoundaryState) = 1 AndAlso IsAtSafeCycleBoundary() Then Return
            Dim r150ReadSucceeded As Boolean
            Dim r151ReadSucceeded As Boolean
            Dim r152ReadSucceeded As Boolean
            Dim r150High As Boolean
            If automaticModeEnabled Then r150High = ReadRegisterSignal("R150", AddressOf plc.ReadR150, r150ReadSucceeded)
            Dim pollR151 As Boolean
            SyncLock stateLock
                pollR151 = automaticModeEnabled OrElse
                           (manualModeEnabled AndAlso cycle.IsManualCycle AndAlso cycle.TrayConfirmed)
            End SyncLock
            Dim r151High As Boolean
            If pollR151 Then r151High = ReadRegisterSignal("R151", AddressOf plc.ReadR151, r151ReadSucceeded)
            Dim r152High As Boolean = ReadRegisterSignal("R152", AddressOf plc.ReadR152, r152ReadSucceeded)
            If stopped Then Return
            Dim allReadsSucceeded As Boolean = smokeReadSucceeded AndAlso r152ReadSucceeded AndAlso
                (Not automaticModeEnabled OrElse r150ReadSucceeded) AndAlso
                (Not pollR151 OrElse r151ReadSucceeded)
            ReportConnectionStatus(If(allReadsSucceeded, "通信正常", "响应异常"))
            If automaticModeEnabled AndAlso Not ObserveAutomaticInputBaseline(
                pollGeneration, r150ReadSucceeded AndAlso Not r150High,
                r151ReadSucceeded AndAlso Not r151High, r152ReadSucceeded AndAlso Not r152High) Then Return
            Dim r150Accepted As Boolean
            Dim r151Accepted As Boolean
            Dim r152Accepted As Boolean
            Dim r152Ignored As Boolean
            Dim trayPreparationRecoveryReleased As Boolean

            Dim pollRequestsAccepted As Boolean
            SyncLock stateLock
                pollRequestsAccepted = Not stopped AndAlso pollGeneration = requestGeneration
                If pollRequestsAccepted Then
                    If r150ReadSucceeded AndAlso Not r150High Then
                        r150RequestConsumed = False
                        If currentState = PlcAutomaticTestState.WaitingTrayPreparationRecovery Then
                            trayPreparationRecoveryCode = String.Empty
                            trayPreparationRetryPending = False
                            trayRequestPending = False
                            trayPreparationRecoveryReleased = True
                            currentState = PlcAutomaticTestState.Idle
                        End If
                    End If
                    If r151ReadSucceeded AndAlso Not r151High Then r151RequestConsumed = False
                    If r152ReadSucceeded AndAlso Not r152High Then r152RequestConsumed = False

                    If r150ReadSucceeded AndAlso r150High AndAlso Not r150RequestConsumed Then
                        r150RequestConsumed = True
                        trayRequestPending = True
                        r150Accepted = True
                    End If
                    If r152ReadSucceeded AndAlso r152High AndAlso Not r152RequestConsumed Then
                        r152RequestConsumed = True
                        If Not sortingRequestPending Then
                            Dim requestState = CaptureR152TestStateLocked()
                            If requestState = PlcR152TestState.NoTestStarted AndAlso
                               (Not cycle.TrayConfirmed OrElse currentState = PlcAutomaticTestState.Fault) Then
                                r152Ignored = True
                            Else
                                sortingRequestPending = True
                                sortingRequestTestStateAtCapture = requestState
                                sortingRequestWaitingReported = False
                                If Not cycle.TestStarted AndAlso Not cycle.IsNgPointRetest Then testRequestPending = False
                                r152Accepted = True
                            End If
                        End If
                    End If
                    If r151ReadSucceeded AndAlso r151High AndAlso Not r151RequestConsumed Then
                        r151RequestConsumed = True
                        If cycle.TrayConfirmed AndAlso (Not sortingRequestPending OrElse cycle.IsNgPointRetest) Then
                            testRequestPending = True
                            r151Accepted = True
                        End If
                    End If
                End If
            End SyncLock
            If Not pollRequestsAccepted Then Return

            If pollRequestsAccepted Then
                If r150Accepted Then ReportAutomaticEventSafely("检测到R150=1，托盘扫码请求已记录")
                If r151Accepted Then ReportAutomaticEventSafely("检测到R151=1，测试请求已记录")
                If r152Accepted Then ReportAutomaticEventSafely("检测到R152=1，NG分选请求已记录")
                If r152Ignored Then ReportAutomaticEventSafely("忽略R152：没有已确认的托盘或流程异常，未发送R162")
            End If
            If trayPreparationRecoveryReleased Then
                ReportAutomaticEventSafely("检测到R150=0，已释放准备失败的托盘；等待新的R150请求")
                host.ReportAutomaticStatus("托盘准备请求已复位，等待新托盘")
            End If

            ProcessPendingRequests(pollGeneration)
        Catch ex As Exception
            EnterFault(ex)
        Finally
            Volatile.Write(pollBusy, 0)
            TryCompleteBoundaryPause()
        End Try
    End Sub

    Private Function ObserveAutomaticInputBaseline(generation As Integer, r150Low As Boolean,
                                                   r151Low As Boolean, r152Low As Boolean) As Boolean
        Dim message As String
        SyncLock stateLock
            If stopped OrElse generation <> requestGeneration Then Return False
            If Not waitingForIdleInputs Then Return True
            If r150Low AndAlso r151Low AndAlso r152Low Then
                waitingForIdleInputs = False
                idleInputWaitMessage = String.Empty
                r150RequestConsumed = False
                r151RequestConsumed = False
                r152RequestConsumed = False
                message = "PLC旧请求已归零，等待新的R150扫码请求"
            Else
                Dim pending As New List(Of String)()
                If Not r150Low Then pending.Add("R150")
                If Not r151Low Then pending.Add("R151")
                If Not r152Low Then pending.Add("R152")
                message = "等待PLC旧请求归零：" & String.Join("、", pending)
                If message = idleInputWaitMessage Then Return False
                idleInputWaitMessage = message
            End If
        End SyncLock
        host.ReportAutomaticStatus(message)
        ReportAutomaticEventSafely(message)
        'The baseline poll only arms inputs; requests are accepted on later polls.
        Return False
    End Function

    Private Function PollSmokeInputIfDue() As Boolean
        Dim nowUtc As DateTime = DateTime.UtcNow
        SyncLock stateLock
            If lastSmokeInputPollAtUtc <> DateTime.MinValue AndAlso
               (nowUtc - lastSmokeInputPollAtUtc).TotalMilliseconds < SmokeInputPollIntervalMs Then
                Return lastSmokeInputReadSucceeded
            End If
            lastSmokeInputPollAtUtc = nowUtc
        End SyncLock

        Dim readSucceeded As Boolean
        Dim inputHigh As Boolean = ReadRegisterSignal("X1F", AddressOf plc.ReadX1F, readSucceeded)
        Dim observedAtUtc As DateTime = DateTime.UtcNow
        SyncLock stateLock
            lastSmokeInputReadSucceeded = readSucceeded
        End SyncLock
        Dim smokeHost As IPlcSmokeMonitorHost = TryCast(host, IPlcSmokeMonitorHost)
        If smokeHost Is Nothing Then Return readSucceeded

        If readSucceeded Then
            smokeHost.ReportPlcSmokeInput(inputHigh, observedAtUtc)
        Else
            smokeHost.ReportPlcSmokeInputReadFailure("PLC烟感输入 X1F 读取失败。", observedAtUtc)
        End If
        Return readSucceeded
    End Function

    Private Function CaptureR152TestStateLocked() As PlcR152TestState
        If cycle.IsNgPointRetest Then
            Return If(currentState = PlcAutomaticTestState.Fault, PlcR152TestState.TestFaulted, PlcR152TestState.TestInProgress)
        End If
        If pendingNgSelection IsNot Nothing OrElse completedTrayWithoutSorting.Length > 0 Then Return PlcR152TestState.TestCompleted
        If Not cycle.TestStarted Then Return PlcR152TestState.NoTestStarted
        If currentState = PlcAutomaticTestState.Fault Then Return PlcR152TestState.TestFaulted
        If cycle.FinalResultPublished AndAlso cycle.R161Written Then Return PlcR152TestState.TestCompleted
        Return PlcR152TestState.TestInProgress
    End Function

    Private Function IsAtSafeCycleBoundary() As Boolean
        Dim current As PlcAutomaticTestState = Me.State
        SyncLock stateLock
            Return (current = PlcAutomaticTestState.Idle OrElse current = PlcAutomaticTestState.Fault) AndAlso
                   Not trayRequestPending AndAlso Not testRequestPending AndAlso Not sortingRequestPending AndAlso
                   Not trayPreparationInProgress AndAlso Not manualTrayCodePending AndAlso
                   String.IsNullOrWhiteSpace(cycle.TrayCode)
        End SyncLock
    End Function

    Private Sub ProcessPendingRequests(ByVal pollGeneration As Integer)
        Dim retryTestCompletion As Boolean
        SyncLock stateLock
            If stopped OrElse pollGeneration <> requestGeneration Then Return
            If sortingRequestPending AndAlso
               sortingRequestTestStateAtCapture = PlcR152TestState.TestInProgress AndAlso
               currentState = PlcAutomaticTestState.Fault Then
                sortingRequestTestStateAtCapture = PlcR152TestState.TestFaulted
                sortingRequestWaitingReported = False
            End If
            retryTestCompletion = cycle.FinalResultPublished AndAlso Not cycle.R161Written
        End SyncLock

        'Release the completed tray before consuming a queued R150/R151 request.
        If retryTestCompletion Then SendTestCompletionSignal()

        Dim retryTrayPreparation As Boolean
        Dim retryTrayCode As String = String.Empty
        SyncLock stateLock
            If currentState = PlcAutomaticTestState.WaitingTrayPreparationRecovery AndAlso
               trayPreparationRetryPending AndAlso Not trayPreparationInProgress AndAlso
               Not String.IsNullOrWhiteSpace(trayPreparationRecoveryCode) Then
                retryTrayPreparation = True
                retryTrayCode = trayPreparationRecoveryCode
                trayPreparationRetryPending = False
                trayPreparationInProgress = True
            End If
        End SyncLock
        If retryTrayPreparation Then
            Try
                PrepareTrayAndConfirm(retryTrayCode, pollGeneration)
            Finally
                SyncLock stateLock
                    trayPreparationInProgress = False
                End SyncLock
            End Try
        End If

        Dim canPrepareTray As Boolean
        Dim trayRequestWaitMessage As String = String.Empty
        SyncLock stateLock
            canPrepareTray = trayRequestPending AndAlso Not trayPreparationInProgress AndAlso
                             Not manualTrayCodePending AndAlso String.IsNullOrWhiteSpace(cycle.TrayCode) AndAlso
                             DateTime.UtcNow >= nextTrayScanRetryAtUtc
            If canPrepareTray Then
                trayRequestPending = False
                trayPreparationInProgress = True
                nextTrayScanRetryAtUtc = DateTime.MinValue
                trayRequestBlockedReason = String.Empty
            ElseIf trayRequestPending Then
                Dim blockedReason As String
                If trayPreparationInProgress Then
                    blockedReason = "扫码流程正在处理中"
                ElseIf manualTrayCodePending Then
                    blockedReason = "等待手工输入托盘码"
                ElseIf Not String.IsNullOrWhiteSpace(cycle.TrayCode) Then
                    blockedReason = "当前托盘状态尚未释放，托盘码=" & cycle.TrayCode
                ElseIf DateTime.UtcNow < nextTrayScanRetryAtUtc Then
                    blockedReason = "等待扫码重试时间"
                Else
                    blockedReason = "扫码条件尚未满足"
                End If
                If Not String.Equals(trayRequestBlockedReason, blockedReason, StringComparison.Ordinal) Then
                    trayRequestBlockedReason = blockedReason
                    trayRequestWaitMessage = "R150请求已保留，暂未触发扫码：" & blockedReason
                End If
            End If
        End SyncLock
        If trayRequestWaitMessage.Length > 0 Then ReportAutomaticEventSafely(trayRequestWaitMessage)

        If canPrepareTray Then
            Try
                BeginTrayCodeRead(pollGeneration)
            Catch ex As Exception
                EnterFault(ex)
            Finally
                SyncLock stateLock
                    trayPreparationInProgress = False
                End SyncLock
            End Try
        End If

        Dim confirmTray As Boolean
        SyncLock stateLock
            confirmTray = trayConfirmationPending AndAlso Not cycle.TrayConfirmed
        End SyncLock
        If confirmTray Then ConfirmTrayCodeWithPlc()

        Dim startTest As Boolean
        Dim waitForTrayConfirmation As Boolean
        Dim manualCycle As Boolean
        Dim ngPointFixtureTimedOut As Boolean
        SyncLock stateLock
            ngPointFixtureTimedOut = cycle.IsNgPointRetest AndAlso currentState = PlcAutomaticTestState.WaitingFixturePressed AndAlso
                                     Not testRequestPending AndAlso DateTime.UtcNow >= cycle.NgPointFixtureDeadlineUtc
            startTest = testRequestPending AndAlso Not cycle.TestStarted AndAlso cycle.TrayConfirmed AndAlso
                        currentState <> PlcAutomaticTestState.Fault AndAlso (Not sortingRequestPending OrElse cycle.IsNgPointRetest)
            manualCycle = cycle.IsManualCycle
            waitForTrayConfirmation = testRequestPending AndAlso Not cycle.TrayConfirmed AndAlso
                                      Not testTrayConfirmationWaitingReported
            If waitForTrayConfirmation Then testTrayConfirmationWaitingReported = True
        End SyncLock
        If ngPointFixtureTimedOut Then
            EnterFault(New TimeoutException("30秒内未收到NG点测试的PLC针床到位信号 R151=1。"))
            Return
        End If
        If waitForTrayConfirmation Then
            ReportAutomaticEventSafely("R151测试请求已暂存，等待托盘码准备完成并发送R160=1")
        End If
        If startTest Then
            Dim prerequisitesReady As Boolean = False
            Dim prerequisiteFailure As String = String.Empty
            Try
                If manualCycle Then
                    Dim manualHost As IManualTestHost = TryCast(host, IManualTestHost)
                    If manualHost Is Nothing Then Throw New InvalidOperationException("手动测试宿主不可用。")
                    manualHost.EnsureManualTestReady()
                    prerequisitesReady = True
                Else
                    prerequisitesReady = host.CanStartAutomaticTest()
                End If
            Catch ex As Exception
                prerequisiteFailure = ex.Message
                Debug.WriteLine("PLC automatic test prerequisite check failed: " & ex.Message)
            End Try

            If prerequisitesReady Then
                SyncLock stateLock
                    If Not stopped AndAlso pollGeneration = requestGeneration AndAlso
                       testRequestPending AndAlso Not cycle.TestStarted AndAlso cycle.TrayConfirmed AndAlso
                       (Not sortingRequestPending OrElse cycle.IsNgPointRetest) Then
                        testRequestPending = False
                        testPrerequisiteWaitingReported = False
                        testTrayConfirmationWaitingReported = False
                        cycle.TestStarted = True
                    Else
                        startTest = False
                    End If
                End SyncLock
                If startTest Then
                    Try
                        BeginInitialTest()
                    Catch ex As Exception
                        EnterFault(ex)
                    End Try
                End If
            ElseIf Not testPrerequisiteWaitingReported Then
                testPrerequisiteWaitingReported = True
                Dim waitingMessage As String = If(manualCycle,
                                                  "手动启动请求已暂存，等待测试前置条件满足",
                                                  "R151测试请求已暂存，等待测试前置条件满足")
                If manualCycle AndAlso prerequisiteFailure.Length > 0 Then waitingMessage &= "：" & prerequisiteFailure
                ReportAutomaticEventSafely(waitingMessage)
                If manualCycle AndAlso prerequisiteFailure.Length > 0 Then host.ReportAutomaticStatus(waitingMessage)
            End If
        End If

        Dim startSorting As Boolean
        Dim reportSortingWait As Boolean
        Dim sortingWaitMessage As String = String.Empty
        SyncLock stateLock
            startSorting = sortingRequestPending AndAlso Not cycle.IsNgPointRetest AndAlso
                           sortingRequestTestStateAtCapture <> PlcR152TestState.TestFaulted AndAlso
                           (pendingNgSelection IsNot Nothing OrElse completedTrayWithoutSorting.Length > 0 OrElse
                            (sortingRequestTestStateAtCapture = PlcR152TestState.NoTestStarted AndAlso
                             cycle.TrayConfirmed AndAlso Not cycle.TestStarted AndAlso currentState <> PlcAutomaticTestState.Fault))
            If sortingRequestPending AndAlso Not startSorting AndAlso Not sortingRequestWaitingReported Then
                Select Case sortingRequestTestStateAtCapture
                    Case PlcR152TestState.TestFaulted
                        reportSortingWait = True
                        sortingRequestWaitingReported = True
                        sortingWaitMessage = "R152在测试异常期间到达；结果无效，等待人工停止或恢复"
                    Case PlcR152TestState.TestInProgress
                        reportSortingWait = True
                        sortingRequestWaitingReported = True
                        sortingWaitMessage = If(cycle.FinalResultPublished,
                                                "R152分选请求已暂存，等待R161测试完成确认",
                                                "R152分选请求已暂存，等待当前测试结果")
                End Select
            End If
            If startSorting Then sortingRequestWaitingReported = False
        End SyncLock
        If reportSortingWait Then ReportAutomaticEventSafely(sortingWaitMessage)
        If startSorting Then
            Dim selection As PendingNgSelection
            SyncLock stateLock
                selection = pendingNgSelection
            End SyncLock
            If selection IsNot Nothing Then
                PublishNgGrades(selection)
            Else
                SendNoSortingCompletionSignal()
            End If
        End If
    End Sub

    Private Function IsRequestGenerationCurrent(ByVal expectedGeneration As Integer) As Boolean
        SyncLock stateLock
            Return Not stopped AndAlso requestGeneration = expectedGeneration
        End SyncLock
    End Function

    Public Sub RequestStopCurrentCycle()
        Dim cancelledTrayRequest As Boolean
        SyncLock stateLock
            If stopped Then Return
            requestGeneration += 1
            manualCycleRequestInProgress = False
            cancelledTrayRequest = trayRequestPending OrElse trayPreparationInProgress OrElse manualTrayCodePending
            trayRequestPending = False
            testRequestPending = False
            sortingRequestPending = False
            sortingRequestTestStateAtCapture = PlcR152TestState.NoTestStarted
            waitingForIdleInputs = True
            idleInputWaitMessage = String.Empty
            pendingNgSelection = Nothing
            completedTrayWithoutSorting = String.Empty
            trayPreparationInProgress = False
            trayPreparationRecoveryCode = String.Empty
            trayPreparationRetryPending = False
            manualTrayCodePending = False
            nextTrayScanRetryAtUtc = DateTime.MinValue
            trayConfirmationPending = False
            testPrerequisiteWaitingReported = False
            testTrayConfirmationWaitingReported = False
            sortingRequestWaitingReported = False
            trayRequestBlockedReason = String.Empty
            cycle.Reset()
            currentState = PlcAutomaticTestState.Idle
        End SyncLock
        If cancelledTrayRequest Then
            ReportAutomaticEventSafely("停止操作已取消当前R150扫码请求；如PLC仍保持R150=1，需先复位为0再重新置1")
        End If
        ReportAutomaticEventSafely(If(manualPolling, "手动流程已复位，等待主页面启动测试", "自动流程已复位，等待新托盘"))
        host.ReportAutomaticStatus("测试已停止，等待托盘进入")
    End Sub

    Private Sub TryCompleteBoundaryPause()
        If Volatile.Read(pauseAtBoundaryState) <> 1 OrElse
           Volatile.Read(pollBusy) <> 0 OrElse
           Not IsAtSafeCycleBoundary() Then Return
        If Interlocked.CompareExchange(pauseAtBoundaryState, 2, 1) <> 1 Then Return

        Dim callback As Action = Nothing
        SyncLock stateLock
            callback = boundaryPauseCallback
            boundaryPauseCallback = Nothing
        End SyncLock
        If callback IsNot Nothing Then
            Try
                callback()
            Catch ex As Exception
                Debug.WriteLine("PLC boundary-pause callback failed: " & ex.Message)
            End Try
        End If
    End Sub

    Private Sub BeginTrayCodeRead(ByVal expectedGeneration As Integer)
        If Not IsRequestGenerationCurrent(expectedGeneration) Then
            ReportAutomaticEventSafely("R150扫码请求在启动前被流程停止/复位取消")
            Return
        End If
        MoveTo(PlcAutomaticTestState.ReadingTrayCode, "收到R150，触发扫码并读取托盘码")
        ReportAutomaticEventSafely("托盘到位，开始扫码")
        If Not IsRequestGenerationCurrent(expectedGeneration) Then
            ReportAutomaticEventSafely("流程已停止/复位，未触发本次扫码")
            Return
        End If
        Dim trayCode As String
        Try
            scanner.TriggerScan()
            trayCode = scanner.ReadTrayCode(1500)
        Catch ex As Exception
            If Not IsRequestGenerationCurrent(expectedGeneration) Then
                ReportAutomaticEventSafely("扫码期间流程已停止/复位，本次扫码失败结果已丢弃")
                Return
            End If
            ReportAutomaticEventSafely("托盘扫码失败：" & ex.Message & "，请手工输入托盘码或取消后自动重试")
            PromptManualTrayCode("扫码失败：" & ex.Message, expectedGeneration)
            Return
        End Try
        If Not IsRequestGenerationCurrent(expectedGeneration) Then
            ReportAutomaticEventSafely("扫码期间流程已停止/复位，本次扫码结果已丢弃")
            Return
        End If
        If Not host.ValidateTrayCode(trayCode) Then
            If Not IsRequestGenerationCurrent(expectedGeneration) Then Return
            ReportAutomaticEventSafely("未读取到有效托盘码，请手工输入托盘码或取消后自动重试")
            PromptManualTrayCode("未识别到托盘码或托盘码长度不符合设置。", expectedGeneration)
            Return
        End If
        If Not IsRequestGenerationCurrent(expectedGeneration) Then Return
        ReportAutomaticEventSafely("扫码成功，托盘码：" & trayCode.Trim())
        AcceptTrayCode(trayCode, expectedGeneration)
    End Sub

    Private Sub AcceptManualTrayCode(ByVal trayCode As String)
        If stopped OrElse Not manualTrayCodePending Then Return
        Dim manualGeneration As Integer
        SyncLock stateLock
            manualGeneration = manualTrayCodeGeneration
        End SyncLock
        If Not host.ValidateTrayCode(trayCode) Then
            PromptManualTrayCode("手工输入的托盘码为空或长度不符合设置，请重新输入。", manualGeneration)
            Return
        End If
        SyncLock stateLock
            If stopped OrElse requestGeneration <> manualGeneration OrElse Not manualTrayCodePending Then Return
            manualTrayCodePending = False
            trayRequestBlockedReason = String.Empty
            nextTrayScanRetryAtUtc = DateTime.MinValue
        End SyncLock
        Try
            ReportAutomaticEventSafely("手工输入托盘码已确认")
            AcceptTrayCode(trayCode, manualGeneration)
        Catch ex As Exception
            EnterFault(ex)
        End Try
    End Sub

    Private Sub PromptManualTrayCode(ByVal reason As String, ByVal expectedGeneration As Integer)
        SyncLock stateLock
            If stopped OrElse requestGeneration <> expectedGeneration Then Return
            manualTrayCodePending = True
            manualTrayCodeGeneration = expectedGeneration
        End SyncLock
        MoveTo(PlcAutomaticTestState.WaitingManualTrayCode, reason & "请手工输入托盘码。")
        host.RequestManualTrayCode(AddressOf AcceptManualTrayCode, AddressOf CancelManualTrayCode)
    End Sub

    Private Sub CancelManualTrayCode()
        If stopped Then Return
        SyncLock stateLock
            manualTrayCodePending = False
            trayRequestBlockedReason = String.Empty
            If String.IsNullOrWhiteSpace(cycle.TrayCode) Then
                trayRequestPending = True
                nextTrayScanRetryAtUtc = DateTime.UtcNow.AddSeconds(2)
            End If
        End SyncLock
        ReportAutomaticEventSafely("手工输入已取消，约2秒后自动重新扫码")
        MoveTo(PlcAutomaticTestState.WaitingTrayScanRetry, "手工输入已取消，约2秒后自动重新扫码")
    End Sub

    Private Sub AcceptTrayCode(ByVal trayCode As String, ByVal expectedGeneration As Integer)
        If Not IsRequestGenerationCurrent(expectedGeneration) Then
            ReportAutomaticEventSafely("托盘码确认前流程已停止/复位，已丢弃本次托盘码")
            Return
        End If
        PrepareTrayAndConfirm(trayCode, expectedGeneration)
    End Sub

    Private Sub PrepareTrayAndConfirm(ByVal trayCode As String, ByVal expectedGeneration As Integer)
        If Not IsRequestGenerationCurrent(expectedGeneration) Then Return
        Dim normalizedTrayCode As String = If(trayCode, String.Empty).Trim()
        host.SetTrayCode(normalizedTrayCode)
        Dim measurementChannels As IReadOnlyList(Of Integer) = Nothing
        Dim channelSnapshot As IReadOnlyList(Of Integer) = Nothing
        Try
            host.PrepareAutomaticTray(normalizedTrayCode)
            Dim preparedChannelProvider As IPreparedTrayChannelsProvider = TryCast(host, IPreparedTrayChannelsProvider)
            If preparedChannelProvider Is Nothing Then
                measurementChannels = Array.AsReadOnly(Enumerable.Range(1, 256).ToArray())
            Else
                measurementChannels = preparedChannelProvider.GetPreparedTrayMeasurementChannels()
            End If
            If measurementChannels Is Nothing OrElse measurementChannels.Count = 0 Then
                Throw New NoTestableTrayChannelsException("本托盘没有有效电芯码。")
            End If
            If measurementChannels.Any(Function(channel) channel < 1 OrElse channel > 256) Then
                Throw New InvalidOperationException("自动托盘准备返回了超出范围的通道。")
            End If
            Dim sortedChannels As Integer() = measurementChannels.Distinct().OrderBy(Function(channel) channel).ToArray()
            If sortedChannels.Length <> measurementChannels.Count Then
                Throw New InvalidOperationException("自动托盘准备返回了重复通道。")
            End If
            channelSnapshot = Array.AsReadOnly(sortedChannels)
        Catch ex As Exception
            Dim preparationRequestCancelled As Boolean
            SyncLock stateLock
                If stopped OrElse requestGeneration <> expectedGeneration Then
                    preparationRequestCancelled = True
                Else
                    trayPreparationRecoveryCode = normalizedTrayCode
                    trayPreparationRetryPending = False
                    currentState = PlcAutomaticTestState.WaitingTrayPreparationRecovery
                End If
            End SyncLock
            If preparationRequestCancelled Then
                ReportAutomaticEventSafely("托盘准备期间流程已停止/复位，未向PLC确认本托盘")
                Return
            End If
            If TypeOf ex Is NoTestableTrayChannelsException Then
                ReportAutomaticEventSafely("托盘没有可测电芯，本次测试未启动且未发送R160：" & ex.Message)
                host.ReportAutomaticStatus("托盘没有可测电芯，测试未启动")
            Else
                ReportAutomaticEventSafely("托盘准备失败，托盘码已保留，R160未写入；请开启调试模式后重试：" & ex.Message)
                host.ReportAutomaticStatus("托盘准备失败，已保留当前托盘码；开启调试模式后自动重试")
            End If
            Return
        End Try
        Dim requestCancelled As Boolean
        SyncLock stateLock
            If stopped OrElse requestGeneration <> expectedGeneration Then
                requestCancelled = True
            Else
                cycle.TrayCode = normalizedTrayCode
                cycle.MeasurementChannels = channelSnapshot
                trayConfirmationPending = True
                trayPreparationRecoveryCode = String.Empty
                trayPreparationRetryPending = False
            End If
        End SyncLock
        If requestCancelled Then
            ReportAutomaticEventSafely("托盘准备期间流程已停止/复位，未向PLC确认本托盘")
            Return
        End If
        ConfirmTrayCodeWithPlc()
    End Sub

    Public Sub RequestTrayPreparationRetry()
        If Not host.IsDebugModeEnabled() Then Return
        SyncLock stateLock
            If stopped OrElse currentState <> PlcAutomaticTestState.WaitingTrayPreparationRecovery OrElse
               trayPreparationInProgress OrElse trayPreparationRetryPending OrElse
               String.IsNullOrWhiteSpace(trayPreparationRecoveryCode) Then Return
            trayPreparationRetryPending = True
        End SyncLock
        ReportAutomaticEventSafely("调试模式已开启，准备重试当前托盘")
    End Sub

    Private Sub ConfirmTrayCodeWithPlc()
        Dim manualCycle As Boolean
        Dim writeGeneration As Integer
        SyncLock stateLock
            If stopped OrElse Not trayConfirmationPending OrElse cycle.TrayConfirmed OrElse r160WriteInProgress Then Return
            r160WriteInProgress = True
            manualCycle = cycle.IsManualCycle
            writeGeneration = requestGeneration
        End SyncLock
        Try
            ReportAutomaticEventSafely("上位机准备写入PLC寄存器 R160=1")
            SyncLock stateLock
                If stopped OrElse requestGeneration <> writeGeneration Then Return
                plc.WriteR160()
                If stopped OrElse requestGeneration <> writeGeneration Then Return
                trayConfirmationPending = False
                '只表示本机已发送R160，不表示PLC已回复或托盘已到位。
                cycle.TrayConfirmed = True
                If cycle.IsNgPointRetest Then cycle.NgPointFixtureDeadlineUtc = DateTime.UtcNow.AddSeconds(30)
                trayRequestPending = False
                manualTrayCodePending = False
                nextTrayScanRetryAtUtc = DateTime.MinValue
                If manualCycle Then
                    r151RequestConsumed = False
                    testRequestPending = False
                    testPrerequisiteWaitingReported = False
                    testTrayConfirmationWaitingReported = False
                End If
                currentState = PlcAutomaticTestState.WaitingFixturePressed
            End SyncLock
        Catch ex As Exception
            SyncLock stateLock
                If stopped OrElse requestGeneration <> writeGeneration Then Return
                currentState = If(manualCycle, PlcAutomaticTestState.PreparingTest, PlcAutomaticTestState.WaitingR150Reset)
            End SyncLock
            ReportAutomaticEventSafely("上位机发送PLC寄存器 R160=1失败：" & ex.Message)
            Dim retryMessage As String = If(manualCycle,
                                           "手动托盘码的R160通知发送失败，将重试：" & ex.Message,
                                           "PLC寄存器 R160通知发送失败，将重试：" & ex.Message)
            host.ReportAutomaticStatus(retryMessage)
            Return
        Finally
            SyncLock stateLock
                r160WriteInProgress = False
            End SyncLock
        End Try
        If Not IsRequestGenerationCurrent(writeGeneration) Then Return
        ReportAutomaticEventSafely("PLC寄存器 R160=1已发送，等待PLC托盘到位信号 R151=1")
        host.ReportAutomaticStatus("托盘码通知已发送，等待PLC托盘到位 R151=1")
    End Sub

    Private Sub BeginInitialTest()
        Dim isManualCycle As Boolean
        Dim isNgPointRetest As Boolean
        Dim measurementChannels As IReadOnlyList(Of Integer)
        Dim trayCodeSnapshot As String
        Dim initialGeneration As Integer
        SyncLock stateLock
            If stopped OrElse Not cycle.TestStarted OrElse Not cycle.TrayConfirmed OrElse String.IsNullOrWhiteSpace(cycle.TrayCode) Then Return
            isManualCycle = cycle.IsManualCycle
            isNgPointRetest = cycle.IsNgPointRetest
            measurementChannels = cycle.MeasurementChannels
            trayCodeSnapshot = cycle.TrayCode
            initialGeneration = requestGeneration
        End SyncLock

        Dim needNgRetest As Boolean = host.GetNeedNgRetest()
        Dim requiresNgSorting As Boolean = host.RequiresNgSorting()
        Dim maxRetestRounds As Integer = Math.Max(0, host.GetRetestRoundCount())
        SyncLock stateLock
            If Not IsCurrentTestCycleLocked(initialGeneration, trayCodeSnapshot, isManualCycle, measurementChannels) Then Return
            cycle.NeedNgRetest = needNgRetest AndAlso Not isNgPointRetest
            cycle.RequiresNgSorting = requiresNgSorting
            cycle.MaxRetestRounds = maxRetestRounds
            cycle.CurrentRetestRound = 0
            cycle.CurrentNgChannels.Clear()
            cycle.NgGradesWrittenChannels.Clear()
            cycle.FinalResultPublished = False
            cycle.NgGradesWritten = False
            cycle.R161Written = False
        End SyncLock

        If isManualCycle Then
            If Not TryMoveToCurrentManualCycle(initialGeneration, trayCodeSnapshot, measurementChannels,
                                               PlcAutomaticTestState.PreparingTest, "R151已到位，开始手选通道测试准备") Then Return
        Else
            MoveTo(PlcAutomaticTestState.PreparingTest, "R151已到位，开始测试准备")
        End If
        Dim initialPassDescription As String = If(isManualCycle,
                                                  String.Format("手选{0}个有效通道初次测试", measurementChannels.Count),
                                                  String.Format("{0}个有效通道初次测试", measurementChannels.Count))
        If isNgPointRetest Then initialPassDescription = String.Format("{0}个NG通道点测", measurementChannels.Count)
        ReportAutomaticEventSafely("收到R151=1，开始" & initialPassDescription)
        If isManualCycle Then
            If Not TryMoveToCurrentManualCycle(initialGeneration, trayCodeSnapshot, measurementChannels,
                                               PlcAutomaticTestState.InitialTesting, "开始" & initialPassDescription) Then Return
        Else
            MoveTo(PlcAutomaticTestState.InitialTesting, "开始" & initialPassDescription)
        End If
        If isManualCycle Then
            Dim manualHost As IManualTestHost = TryCast(host, IManualTestHost)
            If manualHost Is Nothing Then Throw New InvalidOperationException("手动测试宿主不可用。")
            Dim canStart As Func(Of Boolean) = Function() IsCurrentTestCycle(initialGeneration, trayCodeSnapshot, True, measurementChannels)
            Dim completed As Action(Of TestPassResult) =
                Sub(result)
                    If Not IsCurrentTestCycle(initialGeneration, trayCodeSnapshot, True, measurementChannels) Then Return
                    If isNgPointRetest AndAlso (result Is Nothing OrElse Not result.Completed OrElse
                       Not result.Results.Select(Function(item) item.ChannelNumber).OrderBy(Function(channel) channel).SequenceEqual(measurementChannels)) Then
                        TestPassFailed(New InvalidOperationException("NG点测试未返回全部指定通道的结果。"))
                        Return
                    End If
                    InitialPassCompleted(result)
                End Sub
            Dim failed As Action(Of Exception) =
                Sub(ex)
                    If IsCurrentTestCycle(initialGeneration, trayCodeSnapshot, True, measurementChannels) Then TestPassFailed(ex)
                End Sub
            If isNgPointRetest Then
                DirectCast(host, IManualNgPointRetestHost).StartNgPointRetest(trayCodeSnapshot, measurementChannels, canStart, completed, failed)
            Else
                manualHost.StartManualInitialPass(trayCodeSnapshot, measurementChannels, canStart, completed, failed)
            End If
        Else
            host.StartInitialPass(AddressOf InitialPassCompleted, AddressOf TestPassFailed)
        End If
    End Sub

    Private Function TryMoveToCurrentManualCycle(ByVal expectedGeneration As Integer,
                                                 ByVal expectedTrayCode As String,
                                                 ByVal expectedChannels As IReadOnlyList(Of Integer),
                                                 ByVal nextState As PlcAutomaticTestState,
                                                 ByVal message As String) As Boolean
        SyncLock stateLock
            If Not IsCurrentTestCycleLocked(expectedGeneration, expectedTrayCode, True, expectedChannels) Then Return False
            currentState = nextState
        End SyncLock
        host.ReportAutomaticStatus(message)
        Return True
    End Function

    Private Function IsCurrentTestCycle(ByVal expectedGeneration As Integer,
                                        ByVal expectedTrayCode As String,
                                        ByVal expectedManualCycle As Boolean,
                                        ByVal expectedChannels As IReadOnlyList(Of Integer)) As Boolean
        SyncLock stateLock
            Return IsCurrentTestCycleLocked(expectedGeneration, expectedTrayCode, expectedManualCycle, expectedChannels)
        End SyncLock
    End Function

    Private Function IsCurrentTestCycleLocked(ByVal expectedGeneration As Integer,
                                              ByVal expectedTrayCode As String,
                                              ByVal expectedManualCycle As Boolean,
                                              ByVal expectedChannels As IReadOnlyList(Of Integer)) As Boolean
        Return Not stopped AndAlso requestGeneration = expectedGeneration AndAlso
               cycle.TestStarted AndAlso cycle.TrayConfirmed AndAlso
               cycle.IsManualCycle = expectedManualCycle AndAlso
               String.Equals(cycle.TrayCode, expectedTrayCode, StringComparison.Ordinal) AndAlso
               expectedChannels IsNot Nothing AndAlso cycle.MeasurementChannels.SequenceEqual(expectedChannels)
    End Function

    Private Sub InitialPassCompleted(ByVal result As TestPassResult)
        If result Is Nothing OrElse Not result.Completed Then
            TestPassFailed(New InvalidOperationException("初次测试未完成。"))
            Return
        End If
        UpdateNgSet(result)
        ReportAutomaticEventSafely(String.Format("初次测试完成，NG通道 {0} 个", cycle.CurrentNgChannels.Count))
        If ShouldRetest() Then
            StartNextRetest()
        Else
            FinalizeCycle()
        End If
    End Sub

    Private Function ShouldRetest() As Boolean
        SyncLock stateLock
            Return cycle.NeedNgRetest AndAlso cycle.MaxRetestRounds > 0 AndAlso cycle.CurrentNgChannels.Count > 0
        End SyncLock
    End Function

    Private Sub StartNextRetest()
        Dim channels As List(Of Integer)
        Dim retestRound As Integer
        SyncLock stateLock
            If cycle.CurrentRetestRound >= cycle.MaxRetestRounds Then
                FinalizeCycle()
                Return
            End If
            cycle.CurrentRetestRound += 1
            retestRound = cycle.CurrentRetestRound
            channels = cycle.CurrentNgChannels.OrderBy(Function(channel) channel).ToList()
        End SyncLock

        MoveTo(PlcAutomaticTestState.AutoRetesting, String.Format("第 {0} 轮 NG 复测 · 通道 0/{1}", retestRound, channels.Count))
        host.StartRetestPass(channels, retestRound, AddressOf RetestPassCompleted, AddressOf TestPassFailed)
    End Sub

    Private Sub RetestPassCompleted(ByVal result As TestPassResult)
        If result Is Nothing OrElse Not result.Completed Then
            TestPassFailed(New InvalidOperationException("NG复测未完成。"))
            Return
        End If
        UpdateNgSet(result)
        ReportAutomaticEventSafely(String.Format("第{0}轮NG复测完成，剩余NG通道 {1} 个", cycle.CurrentRetestRound, cycle.CurrentNgChannels.Count))
        If ShouldRetest() Then
            StartNextRetest()
        Else
            FinalizeCycle()
        End If
    End Sub

    Private Sub UpdateNgSet(ByVal result As TestPassResult)
        SyncLock stateLock
            For Each item As ChannelTestResult In result.Results
                If item.IsNg Then
                    cycle.CurrentNgChannels.Add(item.ChannelNumber)
                Else
                    cycle.CurrentNgChannels.Remove(item.ChannelNumber)
                End If
            Next
        End SyncLock
    End Sub

    Private Sub FinalizeCycle()
        MoveTo(PlcAutomaticTestState.Finalizing, "测试和复测完成，保存最终结果")
        Try
            If Not cycle.FinalResultPublished Then
                If Not host.PublishFinalCycle(cycle) Then Throw New InvalidOperationException("最终结果发布失败。")
                SyncLock stateLock
                    cycle.FinalResultPublished = True
                End SyncLock
                ReportAutomaticEventSafely("最终测试结果保存完成")
            End If
            SendTestCompletionSignal()
        Catch ex As Exception
            EnterFault(ex)
        End Try
    End Sub

    Private Sub PublishNgGrades(ByVal selection As PendingNgSelection)
        Try
            Dim ngChannels As List(Of Integer)
            SyncLock stateLock
                If Not Object.ReferenceEquals(pendingNgSelection, selection) Then Return
                ngChannels = selection.Channels.OrderBy(Function(item) item).ToList()
            End SyncLock

            If Not selection.GradesWritten Then
                'R152=1后发送最终NG；每个已确认的固定DT地址只在失败重试时跳过。
                If ngChannels.Count > 0 Then
                    ReportAutomaticEventSafely(String.Format("上位机开始写入PLC NG档位，共{0}个点位", ngChannels.Count))
                End If
                Dim channelsToWrite As List(Of Integer)
                SyncLock stateLock
                    channelsToWrite = ngChannels.Where(Function(item) Not selection.WrittenChannels.Contains(item)).ToList()
                End SyncLock
                For channelIndex As Integer = 0 To channelsToWrite.Count - 1
                    Dim channel As Integer = channelsToWrite(channelIndex)

                    Dim dtAddress As Integer = 1000 + channel
                    Try
                        ReportAutomaticEventSafely(String.Format("上位机准备写入PLC寄存器 DT{0}=2", dtAddress))
                        Dim ngFrame As String = PlcAutomationProtocol.BuildNgSelectionFrame(channel)
                        Dim ngFrameForLog As String = ngFrame.Replace(ControlChars.Cr, "<CR>").Replace(ControlChars.Lf, "<LF>")
                        ReportAutomaticEventSafely("PLC串口发送NG档位ASCII帧：" & ngFrameForLog)
                        Dim acknowledgement As String = Nothing
                        SyncLock stateLock
                            If stopped OrElse Not sortingRequestPending OrElse
                               Not Object.ReferenceEquals(pendingNgSelection, selection) Then Return
                            plc.WriteNgSelection(channel, Sub(response) acknowledgement = response)
                            selection.WrittenChannels.Add(channel)
                        End SyncLock
                        If acknowledgement IsNot Nothing Then
                            Dim responseForLog As String = acknowledgement.Replace(ControlChars.Cr, "<CR>").Replace(ControlChars.Lf, "<LF>").Replace(ControlChars.NullChar, "<NUL>")
                            ReportAutomaticEventSafely("PLC串口收到NG档位回传ASCII帧：" & responseForLog)
                        End If
                    Catch ex As Exception
                        ReportAutomaticEventSafely(String.Format("上位机写入PLC寄存器 DT{0}=2失败：{1}", dtAddress, ex.Message))
                        Throw
                    End Try
                    ReportAutomaticEventSafely(String.Format("NG档位已写入PLC：DT{0}=2", dtAddress))
                    If channelIndex < channelsToWrite.Count - 1 Then Thread.Sleep(50)
                Next
                SyncLock stateLock
                    selection.GradesWritten = True
                End SyncLock
            End If
            SendSortingCompletionSignal(selection)
        Catch ex As Exception
                MoveTo(PlcAutomaticTestState.WaitingR152, "NG档位写入失败，等待R152重试：" & ex.Message)
        End Try
    End Sub

    Private Sub SendTestCompletionSignal()
        Dim blockedByPendingSelection As Boolean
        Dim writeGeneration As Integer
        SyncLock stateLock
            If stopped OrElse Not cycle.TrayConfirmed OrElse Not cycle.FinalResultPublished OrElse
               cycle.R161Written OrElse r161WriteInProgress Then Return
            writeGeneration = requestGeneration
            If Not cycle.IsNgPointRetest AndAlso
               ((cycle.RequiresNgSorting AndAlso pendingNgSelection IsNot Nothing) OrElse
                (completedTrayWithoutSorting.Length > 0 AndAlso sortingRequestPending AndAlso
                 sortingRequestTestStateAtCapture = PlcR152TestState.TestCompleted)) Then
                blockedByPendingSelection = True
            Else
                r161WriteInProgress = True
            End If
        End SyncLock
        If blockedByPendingSelection Then
            MoveTo(PlcAutomaticTestState.WaitingR152, "上一托盘分选握手未完成，暂缓当前托盘R161确认")
            Return
        End If
        Try
            ReportAutomaticEventSafely("上位机准备写入PLC寄存器 R161=1")
            SyncLock stateLock
                If stopped OrElse writeGeneration <> requestGeneration Then Return
                plc.WriteR161()
                cycle.R161Written = True
                If cycle.RequiresNgSorting OrElse (cycle.IsNgPointRetest AndAlso pendingNgSelection IsNot Nothing) Then
                    pendingNgSelection = New PendingNgSelection With {
                        .TrayCode = cycle.TrayCode,
                        .Channels = New HashSet(Of Integer)(cycle.CurrentNgChannels)
                    }
                    completedTrayWithoutSorting = String.Empty
                Else
                    completedTrayWithoutSorting = cycle.TrayCode
                End If
                cycle.Reset()
            End SyncLock
        Catch ex As Exception
            ReportAutomaticEventSafely("上位机写入PLC寄存器 R161=1失败：" & ex.Message)
            MoveTo(PlcAutomaticTestState.WaitingR161Ack, "PLC寄存器 R161写入未确认，将重试：" & ex.Message)
            Return
        Finally
            SyncLock stateLock
                r161WriteInProgress = False
            End SyncLock
        End Try
        ReportAutomaticEventSafely("测试结果已保存，PLC寄存器 R161=1（已确认）")
        ReportAutomaticEventSafely("测试结果已保存，释放当前托盘上下文，允许开始下一托盘扫码")
        MoveTo(PlcAutomaticTestState.Idle, "测试完成，等待下一托盘R150；上一份NG结果保留至R152")
    End Sub

    Private Sub SendSortingCompletionSignal(ByVal selection As PendingNgSelection)
        If Not selection.GradesWritten Then
            MoveTo(PlcAutomaticTestState.WaitingR152, "等待NG档位全部写入后发送R162")
            Return
        End If
        Dim currentTrayInProgress As Boolean
        Try
            ReportAutomaticEventSafely("上位机准备写入PLC寄存器 R162=1")
            SyncLock stateLock
                If stopped OrElse Not sortingRequestPending OrElse
                   Not Object.ReferenceEquals(pendingNgSelection, selection) Then Return
                plc.WriteR162()
                sortingRequestPending = False
                sortingRequestTestStateAtCapture = PlcR152TestState.NoTestStarted
                sortingRequestWaitingReported = False
                pendingNgSelection = Nothing
                currentTrayInProgress = Not String.IsNullOrWhiteSpace(cycle.TrayCode)
            End SyncLock
        Catch ex As Exception
            ReportAutomaticEventSafely("上位机写入PLC寄存器 R162=1失败：" & ex.Message)
            MoveTo(PlcAutomaticTestState.WaitingR162Ack, "PLC寄存器 R162写入未确认，将重试：" & ex.Message)
            Return
        End Try
        If selection.Channels.Count > 0 Then
            ReportAutomaticEventSafely(String.Format("托盘{0}的NG档位发送完成（{1}个点位），PLC寄存器 R162=1（已确认）", selection.TrayCode, selection.Channels.Count))
        Else
            ReportAutomaticEventSafely(String.Format("托盘{0}没有NG档位，PLC寄存器 R162=1（已确认）", selection.TrayCode))
        End If
        If Not currentTrayInProgress Then
            MoveTo(PlcAutomaticTestState.Idle, "上一托盘分选握手完成，等待后续PLC请求")
        End If
    End Sub

    Private Sub SendNoSortingCompletionSignal()
        Dim trayCode As String
        Dim beforeTest As Boolean
        Try
            SyncLock stateLock
                If stopped OrElse Not sortingRequestPending OrElse
                   pendingNgSelection IsNot Nothing OrElse
                   sortingRequestTestStateAtCapture = PlcR152TestState.TestFaulted Then Return
                beforeTest = sortingRequestTestStateAtCapture = PlcR152TestState.NoTestStarted AndAlso
                             cycle.TrayConfirmed AndAlso Not cycle.TestStarted AndAlso currentState <> PlcAutomaticTestState.Fault
                If Not beforeTest AndAlso completedTrayWithoutSorting.Length = 0 Then Return
                trayCode = If(beforeTest, cycle.TrayCode, completedTrayWithoutSorting)
                plc.WriteR162()
                If beforeTest Then
                    testRequestPending = False
                    currentState = PlcAutomaticTestState.WaitingFixturePressed
                Else
                    completedTrayWithoutSorting = String.Empty
                End If
                sortingRequestPending = False
                sortingRequestTestStateAtCapture = PlcR152TestState.NoTestStarted
                sortingRequestWaitingReported = False
            End SyncLock
        Catch ex As Exception
            ReportAutomaticEventSafely("上位机写入PLC寄存器 R162=1失败：" & ex.Message)
            MoveTo(PlcAutomaticTestState.WaitingR162Ack, "PLC寄存器 R162写入未确认，将重试：" & ex.Message)
            Return
        End Try
        If beforeTest Then
            ReportAutomaticEventSafely("托盘" & trayCode & "尚未测试，无档位，R162=1（已确认），等待新的R151")
            host.ReportAutomaticStatus("分选握手完成，等待新的R151测试请求")
        Else
            ReportAutomaticEventSafely("托盘" & trayCode & "无需NG分选，PLC寄存器 R162=1（已确认）")
        End If
    End Sub

    Private Sub TestPassFailed(ByVal exception As Exception)
        If exception Is Nothing Then exception = New InvalidOperationException("测试过程失败。")
        If TypeOf exception Is OperationCanceledException Then
            SyncLock stateLock
                requestGeneration += 1
                trayRequestPending = False
                testRequestPending = False
                sortingRequestPending = False
                sortingRequestTestStateAtCapture = PlcR152TestState.NoTestStarted
                waitingForIdleInputs = True
                idleInputWaitMessage = String.Empty
                trayPreparationInProgress = False
                manualTrayCodePending = False
                trayRequestBlockedReason = String.Empty
                nextTrayScanRetryAtUtc = DateTime.MinValue
                trayConfirmationPending = False
                testPrerequisiteWaitingReported = False
                testTrayConfirmationWaitingReported = False
                cycle.Reset()
            End SyncLock
            ReportAutomaticEventSafely("自动测试已手动停止，本托盘流程已复位，等待新托盘")
            MoveTo(PlcAutomaticTestState.Idle, "测试已停止，等待托盘进入")
            Return
        End If
        EnterFault(exception)
    End Sub

    Private Sub ResetCycle()
        SyncLock stateLock
            cycle.Reset()
        End SyncLock
        ReportAutomaticEventSafely("设备已复位，等待下一托盘")
        MoveTo(PlcAutomaticTestState.Idle, "上一托盘流程已复位，等待R150")
    End Sub

    Private Sub EnterFault(ByVal exception As Exception)
        If exception Is Nothing Then exception = New InvalidOperationException("PLC自动流程异常。")
        ReportAutomaticEventSafely("自动流程异常：" & exception.Message)
        MoveTo(PlcAutomaticTestState.Fault, "PLC自动流程异常：" & exception.Message)
    End Sub

    Private Sub MoveTo(ByVal nextState As PlcAutomaticTestState, ByVal message As String)
        SyncLock stateLock
            If stopped Then Return
            currentState = nextState
        End SyncLock
        host.ReportAutomaticStatus(message)
    End Sub

    Private Function ReadRegisterSignal(ByVal registerName As String,
                                        ByVal readSignal As Func(Of Boolean),
                                        ByRef readSucceeded As Boolean) As Boolean
        readSucceeded = False
        Dim signalValue As Boolean
        Try
            signalValue = readSignal()
        Catch ex As Exception
            Dim consecutiveFailures As Integer
            Dim shouldReportFailure As Boolean
            SyncLock stateLock
                consecutiveRegisterReadFailures.TryGetValue(registerName, consecutiveFailures)
                consecutiveFailures += 1
                consecutiveRegisterReadFailures(registerName) = consecutiveFailures
                shouldReportFailure = consecutiveFailures = 1 OrElse consecutiveFailures Mod RegisterReadFailureSummaryInterval = 0
            End SyncLock

            If shouldReportFailure Then
                Dim failureSummary As String = If(consecutiveFailures = 1,
                                                  String.Empty,
                                                  String.Format("（连续失败 {0} 次）", consecutiveFailures))
                ReportAutomaticEventSafely("PLC信号 " & registerName & " 读取失败：" & ex.Message & failureSummary)
            End If
            Return False
        End Try
        readSucceeded = True

        Dim hasPreviousValue As Boolean
        Dim previousValue As Boolean
        Dim recoveredFailures As Integer
        SyncLock stateLock
            hasPreviousValue = lastReportedRegisterValues.TryGetValue(registerName, previousValue)
            lastReportedRegisterValues(registerName) = signalValue
            consecutiveRegisterReadFailures.TryGetValue(registerName, recoveredFailures)
            If recoveredFailures > 0 Then consecutiveRegisterReadFailures.Remove(registerName)
        End SyncLock

        If recoveredFailures > 0 Then
            ReportAutomaticEventSafely(String.Format("PLC寄存器 {0} 通信恢复，之前连续失败 {1} 次", registerName, recoveredFailures))
        End If
        If host.IsDebugModeEnabled() OrElse Not hasPreviousValue OrElse previousValue <> signalValue Then
            ReportAutomaticEventSafely(String.Format("PLC寄存器 {0}={1}", registerName, If(signalValue, "1", "0")))
        End If
        Return signalValue
    End Function

    Private Sub ReportConnectionStatus(ByVal status As String)
        If connectionStatusChanged Is Nothing Then Return
        SyncLock stateLock
            If lastConnectionStatus = status Then Return
            lastConnectionStatus = status
        End SyncLock
        Try
            connectionStatusChanged(status)
        Catch
            'Status display must not interrupt PLC polling or shutdown.
        End Try
    End Sub

    Private Sub ReportAutomaticEventSafely(ByVal message As String)
        Try
            host.ReportAutomaticEvent(message)
        Catch ex As Exception
            Debug.WriteLine("PLC automatic event reporting failed: " & ex.Message)
        End Try
    End Sub

    Public Sub Dispose() Implements IDisposable.Dispose
        [Stop]()
    End Sub
End Class

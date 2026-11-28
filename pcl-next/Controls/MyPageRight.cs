using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using MeloongCore;
using MeloongCore.Extensions;
using Microsoft.VisualBasic.CompilerServices;

namespace PCL
{
    public class MyPageRight : AdornerDecorator
    {
        public int PageUuid = ModBase.GetUuid();

        // “返回顶部” 按钮检测的滚动区域
        public string PanScroll // 需要在 Loaded 之后才能获取到控件，所以不能用 Binding 直接绑定（#6664）
        {
            get
            {
                return Conversions.ToString(GetValue((DependencyProperty)PanScrollProperty));
            }
            set
            {
                SetValue((dynamic)(PanScrollProperty), value);
            }
        }
        private static readonly object PanScrollProperty = DependencyProperty.Register("PanScroll", typeof(string), typeof(MyPageRight), new PropertyMetadata(null));

        // 当前状态
        public enum PageStates
        {
            Empty, // 默认状态，页面全空
            LoaderWait, // 加载环初始等待
            LoaderEnter, // 加载环进入动画
            LoaderStayForce, // 加载环正常显示（强制等待）
            LoaderStay, // 加载环正常显示
            LoaderExit, // 加载环退出动画
            ContentEnter, // 内容进入动画
            ContentStay, // 内容正常显示
            ContentExit, // 刷新导致的全部退出动画，或页面内容退出（子页面更改）导致的全部退出动画
            PageExit // 切换页面导致的全部退出动画
        }
        private PageStates _PageState = PageStates.Empty;
        public PageStates PageState
        {
            get
            {
                return _PageState;
            }
            set
            {
                if (_PageState == value)
                    return;
                _PageState = value;
                Logger.Trace($"页面状态切换为 {value}");
            }
        }

        #region 加载器

        private ModLoader.LoaderBase PageLoader;
        private Action<object, bool> PageLoaderRestartAction;
        private MyLoading PageLoaderUi;
        private FrameworkElement PanLoader;
        private FrameworkElement PanContent;
        private FrameworkElement PanAlways;
        private bool PageLoaderAutoRun;

        // 初始化
        /// <summary>
    /// 表明页面存在需要在后台执行的加载器。
    /// </summary>
    /// <param name="LoaderUi">MyLoading 控件。</param>
    /// <param name="PanLoader">MyLoading 控件对应的卡片。</param>
    /// <param name="PanContent">加载结束后出现的内容容器。</param>
    /// <param name="PanAlways">无论是否在加载总是要显示的容器。可以为 Nothing。</param>
    /// <param name="RealLoader">在工作线程执行的加载器。</param>
    /// <param name="FinishedInvoke">当加载器执行完成，在 UI 线程触发的 UI 初始化事件。</param>
        public void PageLoaderInit<TIn, TOut>(MyLoading LoaderUi, FrameworkElement PanLoader, FrameworkElement PanContent, FrameworkElement PanAlways, ModLoader.LoaderTask<TIn, TOut> RealLoader, Action<ModLoader.LoaderTask<TIn, TOut>> FinishedInvoke = null, Func<TIn> InputInvoke = null, bool AutoRun = true)
        {
            // 初始化参数
            this.PanLoader = PanLoader;
            this.PanContent = PanContent;
            this.PanAlways = PanAlways;
            PageLoader = RealLoader;
            PageLoaderUi = LoaderUi;
            PageLoaderRestartAction = (Input, IsForceRestart) =>
            {
                var TypedInput = Conversions.ToGenericParameter<TIn>(Input);
                RealLoader.Start(RealLoader.StartGetInput(TypedInput, InputInvoke), IsForceRestart);
            };
            PageLoaderAutoRun = AutoRun;
            // 添加结束 Invoke
            if (FinishedInvoke is not null)
            {
                RealLoader.PreviewFinish += (_) =>
        {
            while (PageState == PageStates.PageExit || PageState == PageStates.ContentExit)
                Thread.Sleep(10); // 不在退出动画时执行 UI 线程操作，避免退出动画被重置
            ModBase.RunInUiWait(() => FinishedInvoke(RealLoader));
            Thread.Sleep(20); // 由于大量初始化控件会导致掉帧，延迟触发 State 改变事件
        };
            }
            RealLoader.OnStateChangedUi += (Loader, NewState, OldState) => ModBase.RunInUi(() => PageLoaderState(Loader, NewState, OldState));
            // 隐藏 UI
            PanLoader.Visibility = Visibility.Collapsed;
            PanContent.Visibility = Visibility.Collapsed;
            if (PanAlways is not null)
                PanAlways.Visibility = Visibility.Collapsed;
            // 初次运行加载器
            if (PageLoaderAutoRun)
            {
                // 上下两个重载只有这里不一样
                PageLoader.Start(RealLoader.StartGetInput(default, InputInvoke));
            }
            if (PageLoader.State == ModBase.LoadState.Finished && FinishedInvoke is not null)
            {
                ModBase.RunInUiWait(() => FinishedInvoke(RealLoader)); // 加载器已提前完成，直接触发事件
            }
            // 设置加载环
            PageLoaderUi.State = RealLoader;
            PageLoaderUi.Click += (_, __) => { if (RealLoader.State == ModBase.LoadState.Failed) PageLoaderRestart(); }; // 点击重试事件
        }
        /// <summary>
    /// 表明页面存在需要在后台执行的加载器。
    /// </summary>
    /// <param name="LoaderUi">MyLoading 控件。</param>
    /// <param name="PanLoader">MyLoading 控件对应的卡片。</param>
    /// <param name="PanContent">加载结束后出现的内容容器。</param>
    /// <param name="PanAlways">无论是否在加载总是要显示的容器。可以为 Nothing。</param>
    /// <param name="RealLoader">在工作线程执行的加载器。</param>
    /// <param name="FinishedInvoke">当加载器执行完成，在 UI 线程触发的 UI 初始化事件。</param>
        public void PageLoaderInit<TIn>(MyLoading LoaderUi, FrameworkElement PanLoader, FrameworkElement PanContent, FrameworkElement PanAlways, ModLoader.LoaderCombo<TIn> RealLoader, Action<ModLoader.LoaderCombo<TIn>> FinishedInvoke = null, Func<TIn> InputInvoke = null, bool AutoRun = true)
        {
            // 初始化参数
            this.PanLoader = PanLoader;
            this.PanContent = PanContent;
            this.PanAlways = PanAlways;
            PageLoader = RealLoader;
            PageLoaderUi = LoaderUi;
            PageLoaderRestartAction = (Input, IsForceRestart) =>
            {
                var TypedInput = Conversions.ToGenericParameter<TIn>(Input);
                if ((Input is null || EqualityComparer<TIn>.Default.Equals(TypedInput, default)) && InputInvoke is not null)
                    TypedInput = InputInvoke();
                RealLoader.Start(TypedInput, IsForceRestart);
            };
            PageLoaderAutoRun = AutoRun;
            // 添加结束 Invoke
            if (FinishedInvoke is not null)
            {
                RealLoader.PreviewFinish += (_) =>
        {
            while (PageState == PageStates.PageExit || PageState == PageStates.ContentExit)
                Thread.Sleep(10); // 不在退出动画时执行 UI 线程操作，避免退出动画被重置
            ModBase.RunInUiWait(() => FinishedInvoke(RealLoader));
            Thread.Sleep(20); // 由于大量初始化控件会导致掉帧，延迟触发 State 改变事件
        };
            }
            RealLoader.OnStateChangedUi += (Loader, NewState, OldState) => ModBase.RunInUi(() => PageLoaderState(Loader, NewState, OldState));
            // 隐藏 UI
            PanLoader.Visibility = Visibility.Collapsed;
            PanContent.Visibility = Visibility.Collapsed;
            if (PanAlways is not null)
                PanAlways.Visibility = Visibility.Collapsed;
            // 初次运行加载器
            if (PageLoaderAutoRun)
            {
                // 上下两个重载只有这里不一样
                object Input = null;
                if (InputInvoke is not null)
                    Input = InputInvoke();
                PageLoader.Start(Input);
            }
            if (PageLoader.State == ModBase.LoadState.Finished && FinishedInvoke is not null)
            {
                ModBase.RunInUiWait(() => FinishedInvoke(RealLoader)); // 加载器已提前完成，直接触发事件
            }
            // 设置加载环
            PageLoaderUi.State = RealLoader;
            PageLoaderUi.Click += (_, __) => { if (RealLoader.State == ModBase.LoadState.Failed) PageLoaderRestart(); }; // 点击重试事件
        }
        // 重试
        public void PageLoaderRestart(object Input = null, bool IsForceRestart = true) // 由外部调用的重试
        {
            if (!PageLoaderAutoRun)
                return;
            if (PageLoaderRestartAction is null)
                throw new InvalidOperationException("页面加载器尚未初始化，无法重启。");
            PageLoaderRestartAction(Input, IsForceRestart);
        }

        #endregion

        #region 事件

        // 外部触发的事件
        /// <summary>
    /// 需要切换到当前页面，并且原本的 Loaded 事件已执行完成。
    /// 需要根据加载器状态，从 Empty 切换到 ContentEnter、LoaderWait、LoaderEnter。
    /// </summary>
        public void PageOnEnter()
        {
            Logger.Trace("已触发 PageOnEnter");
            PageEnter?.Invoke();
            switch (PageState)
            {
                case PageStates.Empty:
                    {
                        if (PageLoader is null || PageLoader.State == ModBase.LoadState.Finished || PageLoader.State == ModBase.LoadState.Waiting || PageLoader.State == ModBase.LoadState.Canceled)
                        {
                            // 如果加载器在进入页面时不启动（例如联机），那么在此时就会有 State = Waiting
                            PageState = PageStates.ContentEnter;
                            TriggerEnterAnimation(PanAlways, (FrameworkElement)(PanContent ?? Child));
                        }
                        else if (PageLoader.State == ModBase.LoadState.Loading)
                        {
                            PageState = PageStates.LoaderWait;
                            ModAnimation.AniStart(ModAnimation.AaCode(PageOnLoaderWaitFinished, 400), "PageRight PageChange " + PageUuid);
                        }
                        else // PageLoader.State = LoadState.Failed
                        {
                            PageState = PageStates.LoaderEnter;
                            TriggerEnterAnimation(PanAlways, PanLoader);
                        }

                        break;
                    }
                case PageStates.ContentExit:
                    {
                        // 和上面的一样，但是不管 PanAlways
                        if (PageLoader is null || PageLoader.State == ModBase.LoadState.Finished || PageLoader.State == ModBase.LoadState.Waiting || PageLoader.State == ModBase.LoadState.Canceled)
                        {
                            PageState = PageStates.ContentEnter;
                            TriggerEnterAnimation((FrameworkElement)(PanContent ?? Child));
                        }
                        else if (PageLoader.State == ModBase.LoadState.Loading)
                        {
                            PageState = PageStates.LoaderWait;
                            ModAnimation.AniStart(ModAnimation.AaCode(PageOnLoaderWaitFinished, 400), "PageRight PageChange " + PageUuid);
                        }
                        else // PageLoader.State = LoadState.Failed
                        {
                            PageState = PageStates.LoaderEnter;
                            TriggerEnterAnimation(PanLoader);
                        }

                        break;
                    }
                // 重复调用 PageOnEnter，直接忽略
                case PageStates.ContentEnter:
                    {
                        break;
                    }

                default:
                    {
                        throw new Exception("在状态为 " + PageState.ToString() + " 时触发了 PageOnEnter 事件。");
                    }
            }
        }
        public event PageEnterEventHandler PageEnter;

        public delegate void PageEnterEventHandler();
        /// <summary>
    /// 需要切换到其他页面。
    /// 需要立即切换至 PageExit 或 Empty。
    /// </summary>
        public void PageOnExit()
        {
            Logger.Trace("已触发 PageOnExit");
            PageExit?.Invoke();
            switch (PageState)
            {
                case PageStates.ContentEnter:
                case PageStates.ContentStay:
                    {
                        PageState = PageStates.PageExit;
                        TriggerExitAnimation(PanAlways, (FrameworkElement)(PanContent ?? Child));
                        break;
                    }
                case PageStates.LoaderEnter:
                case PageStates.LoaderStayForce:
                case PageStates.LoaderStay:
                    {
                        PageState = PageStates.PageExit;
                        TriggerExitAnimation(PanAlways, PanLoader);
                        break;
                    }
                case PageStates.LoaderWait:
                    {
                        PageState = PageStates.PageExit;
                        TriggerExitAnimation(PanAlways);
                        break;
                    }
                case PageStates.LoaderExit:
                case PageStates.ContentExit:
                    {
                        PageState = PageStates.PageExit;
                        if (PanAlways is not null)
                            TriggerExitAnimation(PanAlways, (FrameworkElement)(PanContent ?? Child));
                        break;
                    }
                case PageStates.PageExit:
                case PageStates.Empty:
                    {
                        break;
                    }
            }
        }
        public event PageExitEventHandler PageExit;

        public delegate void PageExitEventHandler();
        /// <summary>
    /// 即将切换到其他页面，需要强制完成页面状态清理。
    /// 需要立即切换至 Empty。
    /// </summary>
        public void PageOnForceExit()
        {
            if (PageState == PageStates.Empty)
                return;
            Logger.Trace("已触发 PageOnForceExit");
            PageState = PageStates.Empty;
            ModAnimation.AniStop("PageRight PageChange " + PageUuid);
            // 由于动画会被强制中止，所以需要手动进行隐藏
            if (PageLoader is null)
            {
                Child.Visibility = Visibility.Collapsed;
            }
            else
            {
                PanContent.Visibility = Visibility.Collapsed;
                PanLoader.Visibility = Visibility.Collapsed;
                if (PanAlways is not null)
                    PanAlways.Visibility = Visibility.Collapsed;
            }
        }
        /// <summary>
    /// PanContent 中的子页面改变，需要让当前内容退出，再显示新的内容。
    /// 需要在 PageEnter 事件确认要显示的子页面有哪些。
    /// </summary>
        public void PageOnContentExit()
        {
            Logger.Trace("已触发 PageOnContentExit");
            if (PageLoader is not null && PageLoader.State == ModBase.LoadState.Loading)
            {
                // Loading 的加载器可能触发进一步变化，难以预测会触发子页面的动画还是加载器完成的动画
                throw new Exception("在调用 PageOnContentExit 时，加载器不能为 Loading 状态");
            }
            switch (PageState)
            {
                case PageStates.ContentEnter:
                case PageStates.ContentStay:
                    {
                        PageState = PageStates.ContentExit;
                        TriggerExitAnimation(PanContent);
                        break;
                    }
                case PageStates.LoaderExit:
                    {
                        PageState = PageStates.ContentExit;
                        break;
                    }
                case PageStates.LoaderEnter:
                case PageStates.LoaderStayForce:
                case PageStates.LoaderStay:
                    {
                        PageState = PageStates.ContentExit;
                        TriggerExitAnimation(PanLoader);
                        break;
                    }
                case PageStates.LoaderWait:
                    {
                        PageOnEnter();
                        break;
                    }
                case PageStates.Empty:
                    {
                        // 可能是在离开页面后，其他后台线程调用了本函数，此时不应触发 PageOnEnter()
                        // 例如：在加入联机房间后，切换到其他页面，然后联机房间被解散
                        if (IsLoaded)
                            PageOnEnter();
                        break;
                    }
            }
        }

        // 内部触发的事件
        /// <summary>
    /// 逐个进入动画已执行完成。
    /// 需要根据目前状态，从 ContentEnter 切换到 ContentStay，或从 LoaderEnter 切换到 LoaderStayForce。
    /// </summary>
        private void PageOnEnterAnimationFinished()
        {
            Logger.Trace("已触发 PageOnEnterAnimationFinished");
            switch (PageState)
            {
                case PageStates.ContentEnter:
                    {
                        PageState = PageStates.ContentStay;
                        break;
                    }
                case PageStates.LoaderEnter:
                    {
                        PageState = PageStates.LoaderStayForce;
                        ModAnimation.AniStart(ModAnimation.AaCode(PageOnLoaderStayFinished, 400), "PageRight PageChange " + PageUuid);
                        break;
                    }

                default:
                    {
                        throw new Exception("在状态为 " + PageState.ToString() + " 时触发了 PageOnEnterAnimationFinished 事件。");
                    }
            }
        }
        /// <summary>
    /// 逐个退出动画已执行完成。
    /// 需要根据目前状态，从 AllExit 切换到 Empty，或从 LoaderExit 切换到 ContentEnter，或从 ContentExit 重新触发 PageOnEnter。
    /// </summary>
        private void PageOnExitAnimationFinished()
        {
            Logger.Trace("已触发 PageOnExitAnimationFinished");
            switch (PageState)
            {
                case PageStates.PageExit:
                    {
                        PageState = PageStates.Empty;
                        break;
                    }
                case PageStates.ContentExit:
                    {
                        PageOnEnter();
                        break;
                    }
                case PageStates.LoaderExit:
                    {
                        PageState = PageStates.ContentEnter;
                        TriggerEnterAnimation(PanContent);
                        break;
                    }

                default:
                    {
                        throw new Exception("在状态为 " + PageState.ToString() + " 时触发了 PageOnExitAnimationFinished 事件。");
                    }
            }
        }
        /// <summary>
    /// 加载环进入等待已结束。
    /// 需要从 LoaderWait 切换到 LoaderEnter。
    /// </summary>
        private void PageOnLoaderWaitFinished()
        {
            Logger.Trace("已触发 PageOnLoaderWaitFinished");
            switch (PageState)
            {
                case PageStates.LoaderWait:
                    {
                        PageState = PageStates.LoaderEnter;
                        if (PanAlways is not null && PanAlways.Visibility == Visibility.Collapsed)
                        {
                            TriggerEnterAnimation(PanAlways, PanLoader);
                        }
                        else
                        {
                            TriggerEnterAnimation(PanLoader);
                        }

                        break;
                    }

                default:
                    {
                        throw new Exception("在状态为 " + PageState.ToString() + " 时触发了 PageOnLoaderWaitFinished 事件。");
                    }
            }
        }
        /// <summary>
    /// 加载环展示等待已结束。
    /// 需要从 LoaderStayForce 切换到 LoaderStay 或 LoaderExit。
    /// </summary>
        private void PageOnLoaderStayFinished()
        {
            Logger.Trace("已触发 PageOnLoaderStayFinished");
            switch (PageState)
            {
                case PageStates.LoaderStayForce:
                    {
                        if (PageLoader.State == ModBase.LoadState.Finished)
                        {
                            PageState = PageStates.LoaderExit;
                            TriggerExitAnimation(PanLoader);
                        }
                        else
                        {
                            PageState = PageStates.LoaderStay;
                        }

                        break;
                    }

                default:
                    {
                        throw new Exception("在状态为 " + PageState.ToString() + " 时触发了 PageOnLoaderWaitFinished 事件。");
                    }
            }
        }

        /// <summary>
    /// 全局加载状态已改变。
    /// </summary>
        private void PageLoaderState(object sender, ModBase.LoadState NewState, ModBase.LoadState OldState)
        {
            switch (NewState)
            {
                case ModBase.LoadState.Failed:
                case ModBase.LoadState.Loading:
                    {
                        if (OldState == ModBase.LoadState.Failed || OldState == ModBase.LoadState.Loading)
                            return;
                        Logger.Trace("已触发 PageLoaderState (Start/Refresh)");
                        // （重新）开始运行
                        // 需要从部分状态切换到 ReloadExit
                        switch (PageState)
                        {
                            case PageStates.ContentEnter:
                            case PageStates.ContentStay:
                                {
                                    PageState = PageStates.ContentExit;
                                    TriggerExitAnimation(PanContent);
                                    break;
                                }
                            case PageStates.LoaderExit:
                                {
                                    PageState = PageStates.ContentExit;
                                    break;
                                }
                        }

                        break;
                    }
                case ModBase.LoadState.Finished:
                case ModBase.LoadState.Canceled:
                case ModBase.LoadState.Waiting:
                    {
                        if (!(OldState == ModBase.LoadState.Failed || OldState == ModBase.LoadState.Loading))
                            return;
                        Logger.Trace("已触发 PageLoaderState (Stop/Canceled)");
                        // 运行结束
                        // 需要从 LoaderWait 切换到 ContentEnter，或从 LoaderStay 切换到 LoaderExit
                        switch (PageState)
                        {
                            case PageStates.LoaderWait:
                                {
                                    PageState = PageStates.ContentEnter;
                                    if (PanAlways is not null && PanAlways.Visibility == Visibility.Collapsed)
                                    {
                                        TriggerEnterAnimation(PanAlways, PanContent);
                                    }
                                    else
                                    {
                                        TriggerEnterAnimation(PanContent);
                                    }

                                    break;
                                }
                            case PageStates.LoaderStay:
                                {
                                    PageState = PageStates.LoaderExit;
                                    TriggerExitAnimation(PanLoader);
                                    break;
                                }
                        }

                        break;
                    }
            }
        }

        #endregion

        #region 动画

        // 逐个进入动画
        public void TriggerEnterAnimation(params FrameworkElement[] Elements)
        {
            var RealElements = Elements.Where(e => e is not null);
            foreach (var Element in RealElements)
                Element.Visibility = Visibility.Visible; // 页面均处于默认的隐藏状态
            var AnimatedControls = new List<FrameworkElement>();
            // 基础动画
            foreach (var Element in RealElements)
            {
                foreach (FrameworkElement Control in GetAllAnimControls(Element, true))
                {
                    // 还原被隐藏的卡片的消失动画
                    Control.IsHitTestVisible = true;
                    if (Control.RenderTransform is not null && Control.RenderTransform is TranslateTransform)
                        Control.RenderTransform = null;
                }
                foreach (FrameworkElement Control in GetAllAnimControls(Element))
                {
                    if (Control is MyExtraTextButton)
                    {
                        ((MyExtraTextButton)Control).Show = true;
                    }
                    else
                    {
                        AnimatedControls.Add(Control);
                    }
                }
            }
            // 错峰间隔按控件数量均摊并封顶：控件越多级联越短。
            // 原先每项固定 +25ms，大页面（20+ 控件）要接近一秒才全部落定，观感上像"排队进场"；
            // 单控件的曲线（100ms 淡入 + 250/350ms 位移）保持不变。
            int Stagger = GetStagger(AnimatedControls.Count, 220, 25, 4);
            var AniList = new List<ModAnimation.AniData>();
            int Delay = 0;
            foreach (var Control in AnimatedControls)
            {
                Control.Opacity = 0d;
                Control.RenderTransform = new TranslateTransform(0d, -16);
                // 右侧卡片列表的进场：原先淡入只有 100ms、位移曲线又偏急停，视觉上是"啪"地弹出来。
                // 这里把淡入放到 180ms，位移拆成 6px/320ms + 10px/480ms 两段弱缓动（总位移仍是 16px），
                // 起手更缓、落定更轻，曲线族仍沿用原来的（OutFluent + OutBack）。
                AniList.Add(ModAnimation.AaOpacity(Control, 1d, 180, Delay, new ModAnimation.AniEaseOutFluent(ModAnimation.AniEasePower.Weak)));
                AniList.Add(ModAnimation.AaTranslateY(Control, 6d, 320, Delay, new ModAnimation.AniEaseOutFluent(ModAnimation.AniEasePower.Weak)));
                AniList.Add(ModAnimation.AaTranslateY(Control, 10d, 480, Delay, new ModAnimation.AniEaseOutBack(ModAnimation.AniEasePower.Weak)));
                Delay += Stagger;
            }
            // 滚动条动画
            var Scroll = GetFirstScrollViewer(RealElements);
            if (Scroll is not null)
            {
                if (!(Scroll.RenderTransform is TranslateTransform))
                    Scroll.RenderTransform = new TranslateTransform(10d, 0d);
                AniList.Add(ModAnimation.AaTranslateX(Scroll, -((TranslateTransform)Scroll.RenderTransform).X, 350, 0, new ModAnimation.AniEaseOutFluent()));
            }
            // 结束
            AniList.Add(ModAnimation.AaCode(() => PageOnEnterAnimationFinished(), After: true));
            ModAnimation.AniStart(AniList, "PageRight PageChange " + PageUuid, true);
        }

        // 逐个退出动画
        public void TriggerExitAnimation(params FrameworkElement[] Elements)
        {
            var RealElements = Elements.Where(e => e is not null);
            var AnimatedControls = new List<FrameworkElement>();
            foreach (var Element in RealElements)
            {
                foreach (FrameworkElement Control in GetAllAnimControls(Element))
                {
                    if (Control is MyExtraTextButton)
                    {
                        ((MyExtraTextButton)Control).Show = false;
                    }
                    else
                    {
                        Control.IsHitTestVisible = false;
                        AnimatedControls.Add(Control);
                    }
                }
            }
            // 退出错峰的硬约束：FormMain.PageChangeAnim 在 110ms 就会强制换页，
            // 原先每项固定 +15ms，控件一多后排在后面的项还没淡完就被切走，看起来就是"突然消失"。
            // 这里把错峰总量压到 40ms（70ms 动画 + 40ms 错峰 = 110ms），数量再多也整体同时收。
            int Stagger = GetStagger(AnimatedControls.Count, 40, 15, 0);
            var AniList = new List<ModAnimation.AniData>();
            int Delay = 0;
            foreach (var Control in AnimatedControls)
            {
                AniList.Add(ModAnimation.AaOpacity(Control, -1, 70, Delay));
                AniList.Add(ModAnimation.AaTranslateY(Control, -6, 70, Delay));
                Delay += Stagger;
            }
            // 滚动条动画
            var Scroll = GetFirstScrollViewer(RealElements);
            if (Scroll is not null)
            {
                if (!(Scroll.RenderTransform is TranslateTransform))
                    Scroll.RenderTransform = new TranslateTransform();
                AniList.Add(ModAnimation.AaTranslateX(Scroll, 10d - ((TranslateTransform)Scroll.RenderTransform).X, 90, 0, new ModAnimation.AniEaseInFluent()));
            }
            // 结束
            AniList.Add(ModAnimation.AaCode(() =>
        {
            foreach (var Element in RealElements)
                Element.Visibility = Visibility.Collapsed;
            PageOnExitAnimationFinished();
        }, After: true));
            ModAnimation.AniStart(AniList, "PageRight PageChange " + PageUuid);
        }

        /// <summary>
    /// 计算逐项动画的错峰间隔：错峰总量不超过 Budget，单项不超过 MaxStagger、不小于 MinStagger。
    /// 控件越多间隔越小，保证整段级联时长有上限，不会因为控件数量而无限拉长。
    /// </summary>
        private static int GetStagger(int Count, int Budget, int MaxStagger, int MinStagger)
        {
            if (Count <= 1)
                return 0;
            int Even = Budget / (Count - 1);
            return Math.Max(MinStagger, Math.Min(MaxStagger, Even));
        }

        /// <summary>
    /// 禁用页面切换动画的控件列表。
    /// </summary>
        public List<FrameworkElement> DisabledPageAnimControls = new List<FrameworkElement>();
        /// <summary>
    /// 遍历获取所有需要生成动画的控件。
    /// </summary>
        internal IEnumerable<FrameworkElement> GetAllAnimControls(FrameworkElement Element, bool IgnoreInvisibility = false)
        {
            var AllControls = new List<FrameworkElement>();
            _GetAllAnimControls(Element, ref AllControls, IgnoreInvisibility);
            return AllControls.Except(DisabledPageAnimControls);
        }
        private void _GetAllAnimControls(FrameworkElement Element, ref List<FrameworkElement> AllControls, bool IgnoreInvisibility)
        {
            if (!IgnoreInvisibility && Element.Visibility == Visibility.Collapsed)
                return;
            if (Element is MyCard || Element is MyHint || Element is MyExtraTextButton || Element is TextBlock || Element is MyTextButton)
            {
                AllControls.Add(Element);
            }
            else if (Element is ContentControl)
            {
                var Content = ((ContentControl)Element).Content;
                if (Content is not null && Content is FrameworkElement)
                    _GetAllAnimControls((FrameworkElement)Content, ref AllControls, IgnoreInvisibility);
            }
            else if (Element is Panel)
            {
                foreach (var Element2 in ((Panel)Element).Children)
                {
                    if (Element2 is FrameworkElement)
                        _GetAllAnimControls((FrameworkElement)Element2, ref AllControls, IgnoreInvisibility);
                }
            }
        }

        // 查找列表中的第一个滚动条
        private MyScrollBar GetFirstScrollViewer(IEnumerable<FrameworkElement> Elements)
        {
            MyScrollViewer Viewer = null;
            foreach (var Element in Elements)
            {
                if (Element is MyScrollViewer)
                {
                    Viewer = (MyScrollViewer)Element;
                    goto FindViewer;
                }
                foreach (var Control in LogicalTreeHelper.GetChildren(Element))
                {
                    if (Control is MyScrollViewer)
                    {
                        Viewer = (MyScrollViewer)Control;
                        goto FindViewer;
                    }
                }
            }
            return null;
        FindViewer:
            ;

            if (Viewer.ComputedVerticalScrollBarVisibility != Visibility.Visible)
                return null;
            return Viewer.ScrollBar;
        }

        #endregion

    }
}